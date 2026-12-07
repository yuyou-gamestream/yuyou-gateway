using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Communications;
using SimApi.Controllers;
using static SimApi.Helpers.SimApiError;

namespace YuYou.Gateway.Controllers;

[Route("api/nodes")]
[SimApiAuth("admin")]
public class NodesController(YuyouDb db, NodeRegistryHelper registry, ILogger<NodesController> log)
    : GatewayControllerBase
{
    /// <summary>一次 probe.refresh 的预算：列表页同步做，不能等（§9.1）。</summary>
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromMilliseconds(1200);

    /// <summary>节点自己的配置，读或写都是 5 秒（§9.1）。</summary>
    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(5);

    /// <summary>抓屏 + 编码 + 分片，一共 8 秒。</summary>
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromSeconds(8);
    /// <summary>TargetDto → 只留 id/type/state/info。Type 空时回落 Kind（老数据）。</summary>
    /// <summary>TargetDto → 给前端的那几样。名字来自网关库（Node 不报）。</summary>
    private TargetBrief[] Brief(string nodeId, TargetDto[]? targets)
    {
        // 名字按**节点侧的 target id**（row.Target）对，不是网关自己的 row.Id：
        // `TargetDto.Id` 是节点报上来的那个（fake / pc / 005c…），拿 row.Id 去查
        // 永远查不到 —— 这一页的名字曾经是空的，唯一"能用"的那阵子靠的正好是
        // 早期重命名建出来的半成品行（它的 Id 恰好等于节点侧 id）。
        //
        // 同 Target 出现多行时取第一条（历史数据里可能有占位行），别让一条坏数据
        // 把整页打挂。
        var names = db.Targets.Where(row => row.NodeId == nodeId && row.Target != "")
                              .GroupBy(row => row.Target)
                              .ToDictionary(g => g.Key, g => g.First().Name);

        return (targets ?? []).Select(t => new TargetBrief
        {
            Id = t.Id,
            Type = string.IsNullOrWhiteSpace(t.Type) ? t.Kind : t.Type,
            Name = names.TryGetValue(t.Id, out var named) ? named : "",
            State = t.State,
            Info = t.Info,
        }).ToArray();
    }



    /// <summary>
    /// Every node, with its state read from the registry.
    ///
    /// 这条连接是不是活着，就是"这个节点在不在线"—— Node 主动出站连接，所以没有
    /// 轮询也没有拨号失败这种状态。离线节点仍然显示它上次报的 Target，因为"这台
    /// 机器是什么"在它关机时同样有用。
    /// </summary>
    [HttpPost("list")]
    [SimApiDoc("节点", "节点列表")]
    public NodeItem[] List()
    {
        var nodes = db.Nodes.OrderBy(n => n.Hostname).ToArray();

        return nodes.Select(node =>
        {
            var connection = registry.Get(node.Id);
            var hello = StoredHello(node);

            // 节点离线时，快照里那些 state 已经过期了：它们只会说"我最后一次
            // 是空闲/占用中"，而事实是这台机器根本连不上。照实改成离线。
            // StoredHello 每次都重新反序列化，所以改的是这一次的副本。
            if (connection is null && hello is not null)
            {
                foreach (var target in hello.Targets)
                {
                    target.State = "offline";
                    target.StateDetail = "节点离线";
                    target.SessionId = "";
                }
            }

            var gpus = (hello?.Gpus ?? []).Select(g => new GpuItem(
                g.Id, g.Name, g.VendorId, g.Driver, g.Encoders, g.Codecs)).ToArray();

            return new NodeItem
            {
                Id = node.Id,
                Name = node.Hostname,
                Ip = string.IsNullOrWhiteSpace(node.Ip) ? (hello?.Ip ?? "") : node.Ip,
                Hostname = node.Hostname,
                Os = node.Os,
                NodeVersion = hello?.NodeVersion ?? node.Version,
                State = (connection is null ? NodeState.Offline : NodeState.Online).ToString(),
                Approved = true,
                Online = connection is not null,
                LastSeenAt = node.LastSeenAt,
                Targets = Brief(node.Id, connection?.LiveTargets() ?? hello?.Targets),
                Displays = (hello?.Displays ?? []).Select(d => new DisplayItem(
                    d.Id, d.Label, d.Detail, d.Width, d.Height, d.RefreshMilliHz, d.GpuId, d.HdrActive,
                    d.Primary, d.Attached)).ToArray(),
                Gpus = gpus,
                // 节点直接报的那份更完整（含软件回退）；老节点没报就退回 GPU 汇总
                Encoders = hello?.Encoders is { Length: > 0 }
                    ? hello.Encoders
                    : gpus.SelectMany(g => g.Encoders).Distinct().ToArray(),
                // 插件菜单：类型 + 配置 schema。没有实例，实例在 Targets 里。
                // hello 的原文存在连接上（Caps）：StoredHello 没了 CapsJson 之后是 null，
            // 所以在线时必须从连接取，否则插件菜单永远是空的。
            Plugins = (connection?.Hello?.Plugins ?? hello?.Plugins ?? []).ToArray(),
            };
        }).ToArray();
    }

    // 没有 create：节点带着自己的 token 连上来时自己登记（NodeRegistryHelper.
    // AuthenticateAsync）。管理员在这里能做的是改名和删除。

    /// <summary>
    /// 删除一个节点。
    ///
    /// 用 **1008（凭据失效）** 断开而不是一个"被移除"的专用码：节点对这个码的处理
    /// 是"不重连，等人处理"（§12.2），正是这里想要的。否则它一秒后带着同一个 token
    /// 重连回来，网关又会自动给它建一条新记录 —— 管理员会以为删除没生效。
    ///
    /// 然后连着它的授权一起删，否则「用户 → 节点」会留下悬空引用。
    ///
    /// 删掉之后再重启那台机器，同一个 token 会被当成一台**新**机器：名字回到 hostname，
    /// 授权全空。这就是"移除一台机器"的完整语义。
    /// </summary>
    [HttpPost("delete")]
    [SimApiDoc("节点", "删除节点")]
    public async Task<bool> Delete([FromBody] NodeIdRequest request)
    {
        var node = db.Nodes.FirstOrDefault(n => n.Id == (request.Id ?? ""));
        ErrorWhenNull(node, 404, "节点不存在");

        registry.Detach(node!.Id, "removed by an admin", NodeWsConnection.CloseTokenRevoked);

        foreach (var grant in db.Permissions.Where(p => p.NodeId == node.Id))
            db.Permissions.Remove(grant);

        db.Nodes.Remove(node);
        await db.SaveChangesAsync();

        log.LogInformation("node {NodeId} ({Name}) removed along with its grants", node.Id, node.Hostname);
        return true;
    }

    /// <summary>
    /// 改名。
    ///
    /// 只改名：地址、端口、token 都不是"管理员填的东西"了 —— 节点带着自己的 token
    /// 连上来，网关认 token，地址是连接自己报的。想让某台机器在页面上叫另一个名字，
    /// 能改的只有这一处。
    /// </summary>
    [HttpPost("update")]
    [SimApiDoc("节点", "重命名节点")]
    public async Task<NodeItem> Update([FromBody] NodeUpdateRequest request)
    {
        var node = db.Nodes.FirstOrDefault(n => n.Id == request.Id);
        ErrorWhenNull(node, 404, "节点不存在");

        var name = (request.Name ?? "").Trim();
        ErrorWhen(string.IsNullOrWhiteSpace(name), 400, "名称不能为空");

        // 节点的显示名就是 Hostname 这一列：卡片、授权下拉框、会话列表都读它。
        // 以前这里只调了 SaveChanges 却没改任何字段，改名字等于没改。
        node!.Hostname = name;
        await db.SaveChangesAsync();

        var connection = registry.Get(node.Id);

        // 这个名字是同一个东西的两份记录：数据库里那份给网关自己用（排序、
        // 列表），node.json 里那份是节点自己认的名字。只改一边，下次节点重发
        // hello 或者换一台网关部署，两处就对不上了。
        //
        // 节点此刻不在线也不报错：DB 已经改了，等它下次上线时再同步过去。
        //
        // 注意 hello 会用节点自报的 hostname 覆盖这一列（NodeRegistryHelper.
        // ApplyHelloAsync），所以要让改名活得比一次重连久，必须把名字推给节点。
        if (connection is not null)
        {
            try
            {
                await connection.RequestAsync("config.set",
                                              new { values = new { name } },
                                              TimeSpan.FromSeconds(3), HttpContext.RequestAborted);
            }
            catch
            {
                // 推不动不影响这次保存 —— 名字在网关这边已经生效了。
            }
        }

        return new NodeItem
        {
            Id = node.Id,
            Ip = string.IsNullOrWhiteSpace(node.Ip) ? (StoredHello(node)?.Ip ?? "") : node.Ip,
            Name = node.Hostname,
            Hostname = node.Hostname,
            Os = node.Os,
            NodeVersion = node.Version,
            State = (connection is null ? NodeState.Offline : NodeState.Online).ToString(),
            Approved = true,
            Online = connection is not null,
            LastSeenAt = node.LastSeenAt,
            Targets = Brief(node.Id, connection?.LiveTargets() ?? StoredHello(node)?.Targets),
            Displays = (StoredHello(node)?.Displays ?? []).Select(d => new DisplayItem(
                d.Id, d.Label, d.Detail, d.Width, d.Height, d.RefreshMilliHz, d.GpuId, d.HdrActive,
                d.Primary, d.Attached)).ToArray(),
            Gpus = (StoredHello(node)?.Gpus ?? []).Select(g => new GpuItem(
                g.Id, g.Name, g.VendorId, g.Driver, g.Encoders, g.Codecs)).ToArray(),
            Encoders = (StoredHello(node)?.Gpus ?? []).SelectMany(g => g.Encoders).Distinct().ToArray(),
        };
    }

    /// <summary>
    /// 让节点重新报一次自己（probe.refresh → ack{}，随后节点重发一个全量 hello）。
    /// hello 是事件，所以"有没有报上来"不在这条连接的 ack 里。
    /// </summary>
    [HttpPost("refresh")]
    [SimApiDoc("节点", "刷新节点能力")]
    public async Task Refresh([FromBody] SimApiStringIdOnlyRequest request)
    {
        var node = db.Nodes.Find(request.Id);
        ErrorWhenNull(node, 404, "节点不存在");

        var connection = registry.Get(node!.Id);
        ErrorWhenNull(connection, 409, "节点不在线");

        var ack = await connection!.RequestAsync("probe.refresh", new { }, RefreshTimeout,
                                                 HttpContext.RequestAborted);
        ErrorWhen(ack.Ok is false, 409, "节点没有应答（离线？）");
    }

    /// <summary>
    /// A picture of one Target's screen, right now. The host card uses the
    /// wallpaper instead; this stays for looking at a machine that misbehaves.
    /// </summary>
    [HttpPost("screenshot")]
    [SimApiDoc("节点", "节点当前画面")]
    public async Task<SnapshotItem> Screenshot([FromBody] NodeSnapshotRequest request)
    {
        var node = db.Nodes.Find(request.Id);
        ErrorWhenNull(node, 404, "节点不存在");
        ErrorWhen(string.IsNullOrWhiteSpace(request.TargetId), 400, "缺少 Target");

        var connection = registry.Get(node!.Id);
        ErrorWhenNull(connection, 409, "节点离线");

        var reply = await connection!.RequestBlobAsync("snapshot",
                                                       new
                                                       {
                                                           targetId = request.TargetId,
                                                           maxWidth = request.MaxWidth,
                                                       },
                                                       SnapshotTimeout,
                                                       HttpContext.RequestAborted);

        // 节点说"这张 Target 没有桌面可截"是正常答案，不是网关的错。
        ErrorWhen(!reply.Ok, 409, "节点没有画面（离线或不支持截图？）");

        var mime = string.IsNullOrEmpty(reply.Mime) ? "image/jpeg" : reply.Mime;
        return new SnapshotItem
        {
            NodeId = node.Id,
            TargetId = request.TargetId!,
            Mime = mime,
            DataUri = $"data:{mime};base64,{Convert.ToBase64String(reply.Bytes!)}",
        };
    }

    // ── The node's own configuration ──────────────────────────────────────────
    //
    // Read from the node, edited by an administrator, written back to the node.
    // The gateway keeps no copy: a machine's settings belong to that machine.

    [HttpPost("config-get")]
    [SimApiDoc("节点", "读取节点配置")]
    public async Task<JsonElement> ConfigGet([FromBody] NodeIdRequest request)
    {
        var node = db.Nodes.Find(request.Id ?? "");
        ErrorWhenNull(node, 404, "节点不存在");

        var connection = registry.Get(node!.Id);
        ErrorWhenNull(connection, 409, "节点离线");

        var reply = await connection!.RequestAsync("config.get", new { }, ConfigTimeout,
                                                   HttpContext.RequestAborted);

        // Passed through untouched: the shape belongs to the node, and this
        // gateway has no opinion about what an Xbox node will ask for next.
        ErrorWhen(reply.Ok is false || reply.Data.ValueKind != JsonValueKind.Object, 409,
                  "读不到节点配置（节点离线？）");

        return reply.Data;
    }

    [HttpPost("config-set")]
    [SimApiDoc("节点", "写入节点配置")]
    public async Task ConfigSet([FromBody] NodeConfigRequest request)
    {
        var node = db.Nodes.Find(request.Id ?? "");
        ErrorWhenNull(node, 404, "节点不存在");
        ErrorWhen(request.Values is null, 400, "配置为空");

        var connection = registry.Get(node!.Id);
        ErrorWhenNull(connection, 409, "节点离线");

        // 编辑之前必须先读到：没有读到过的东西不允许被覆盖。这也顺带证明了这条
        // 连接真的活着，而不是一条写进空气里的配置。
        var current = await connection!.RequestAsync("config.get", new { }, ConfigTimeout,
                                                     HttpContext.RequestAborted);
        ErrorWhen(current.Ok is false, 409, "读不到节点配置，不能保存");

        var reply = await connection.RequestAsync("config.set", new { values = request.Values!.Value },
                                                  ConfigTimeout, HttpContext.RequestAborted);
        // ok lives on the envelope, not inside its data — reading it from the
        // wrong place made every successful save look like a refusal.
        ErrorWhen(reply.Ok is false, 500, "节点拒绝了这个配置");
    }

    private static HelloData? StoredHello(NodeEntity node)
    {
        // 快照不再存在库里：资源清单在 Targets 表，实时状态问 registry。
        try
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}









