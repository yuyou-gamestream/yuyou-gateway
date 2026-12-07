using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Controllers;

namespace YuYou.Gateway.Controllers;

/// <summary>
/// Target 的增删、绑定、电源与配置：每条都是薄薄一层，把 REST 请求翻成一条
/// <c>target.*</c> 消息。
///
/// 这里刻意什么都不缓存：Target 的集合与配置由 Node 存储，Gateway 只是编辑器
/// （§3 权威归属）。所以"改完了没有"以 Node 随后重发的全量 hello 为准，不以这一
/// 层的返回值为准 —— 写盘失败时 ack 也会是 ok。
/// </summary>
[Route("api/targets")]
[SimApiAuth]
public class TargetsController(NodeRegistryHelper registry, YuyouDb db) : GatewayControllerBase
{
    /// <summary>发指令或写盘，不等设备开机（§9.1）。</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    /// <summary>现场探测跟列表页同步做，预算 1.2 秒（§9.1）。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1200);

    [HttpPost("add")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "新增 Target")]
    public async Task<TargetAddResult> Add([FromBody] TargetAddRequest request)
    {
        var connection = Require(request.NodeId);

        // id 由网关生成：多实例是 md5(guid)，单实例 Node 会强制改成插件名
        // （一个类型只有一个实例，id 就是它）。所以 web 不必参与算 id。
        var id = string.IsNullOrWhiteSpace(request.Id)
                     ? Md5Of(Guid.NewGuid())
                     : request.Id!.Trim();

        var ack = await connection.RequestAsync("target.add", new TargetAddData
        {
            Type = request.Type ?? "",
            Id = id,
            Label = request.Label ?? "",
            Data = request.Values,
        }, CommandTimeout, HttpContext.RequestAborted);

        Require(ack);

        return ack.As<TargetAddResult>() ?? new TargetAddResult();
    }

    /// <summary>
    /// 重命名资源。**只改网关库**，不发命令给 Node —— Node 既不存也不报名字
    /// （hello 里每个 target 只有 {id,state,info}）。
    /// </summary>
    [HttpPost("rename")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "重命名资源")]
    public async Task Rename([FromBody] TargetRenameRequest request)
    {
        ErrorWhen(string.IsNullOrWhiteSpace(request.NodeId), 400, "缺少节点");
        ErrorWhen(string.IsNullOrWhiteSpace(request.TargetId), 400, "缺少资源");

        // 两种 id 都要认：
        //   节点页给的是**节点侧的 target id**（"fake"、"pc"），主机页给的是网关 Id。
        // 早年这里只按 `t.Id`（网关 Id）查，节点页那一套永远查不到，于是每次都走
        // 下面"建一行占位"那条路 —— 建出来的行 Target 是空的，主机页取列表时撞
        // 重复键，整页 500。查得到才是常态。
        var row = await db.Targets.FirstOrDefaultAsync(
            t => t.NodeId == request.NodeId &&
                 (t.Target == request.TargetId || t.Id == request.TargetId));

        if (row is null)
        {
            // 库里没有这一行：只有在"节点确实报过这张 Target"时才补建，而且补成
            // 一整行（Id 用网关自己的 guid，Target 填节点侧那个）。拿不准就报错，
            // 不要再写半成品 —— 那是下一次 500 的种子。
            var live = registry.Get(request.NodeId)?.LiveTargets()
                ?.FirstOrDefault(t => t.Id == request.TargetId)?.Id;

            ErrorWhen(string.IsNullOrWhiteSpace(live), 404, "这个资源还没上报过，稍后再改名字");

            row = new TargetEntity
            {
                Id = Guid.NewGuid().ToString("n"),
                NodeId = request.NodeId,
                Target = live!,
            };
            db.Targets.Add(row);
        }
        else if (string.IsNullOrWhiteSpace(row.Target))
        {
            // 半成品行（上面说的历史数据）：把 Target 补上，它才是一行真正的资源。
            row.Target = request.TargetId;
        }

        row.Name = (request.Name ?? "").Trim(); // 空 = 界面回落到 id
        await db.SaveChangesAsync();
    }

    [HttpPost("remove")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "删除 Target")]
    public async Task Remove([FromBody] TargetRemoveRequest request)
    {
        var connection = Require(request.NodeId);

        var ack = await connection.RequestAsync("target.remove", new TargetRemoveData
        {
            TargetId = request.TargetId ?? "",
            Force = request.Force,
        }, CommandTimeout, HttpContext.RequestAborted);

        Require(ack);
    }

    /// <summary>这张（或这些）Target 现在到底什么状态。state 可能已经过期。</summary>
    [HttpPost("probe")]
    [SimApiDoc("Target", "现场探测 Target")]
    public async Task<TargetStateData[]> Probe([FromBody] TargetProbeRequest request)
    {
        var connection = Require(request.NodeId);

        var ids = request.TargetIds is { Length: > 0 } given
            ? given
            : connection.LiveTargets().Select(t => t.Id).ToArray();

        if (ids.Length == 0) return [];

        var ack = await connection.RequestAsync("target.probe",
                                                new TargetProbeData { TargetIds = ids },
                                                ProbeTimeout, HttpContext.RequestAborted);
        Require(ack);

        return ack.As<TargetProbeResult>()?.Targets ?? [];
    }

    [HttpPost("/api/target/get")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "读取 Target 配置")]
    public async Task<JsonElement> ConfigGet([FromBody] TargetConfigGetRequest request)
    {
        var connection = Require(request.NodeId);

        var ack = await connection.RequestAsync("target.config.get",
                                                new TargetConfigGetData { TargetId = request.TargetId ?? "" },
                                                CommandTimeout, HttpContext.RequestAborted);
        Require(ack);

        // 字段由 Node 定义（含 type:"secret" 的"有值但读不到"），原样转发。
        return ack.Data;
    }

    [HttpPost("/api/target/set")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "写入 Target 配置")]
    public async Task<TargetConfigSetResult> ConfigSet([FromBody] TargetConfigSetRequest request)
    {
        var connection = Require(request.NodeId);
        ErrorWhen(request.Values is null, 400, "配置为空");

        var ack = await connection.RequestAsync("target.config.set", new TargetConfigSetData
        {
            TargetId = request.TargetId ?? "",
            Data = request.Values,
        }, CommandTimeout, HttpContext.RequestAborted);

        Require(ack);

        return ack.As<TargetConfigSetResult>() ?? new TargetConfigSetResult();
    }

    /// <summary>
    /// 配对。协议里没有 `target.link` 这条命令：配对就是把 pin 写进配置，
    /// 所以它只是 `target.config.set` 的一层方便包装（见 design/gateway-node-protocol.md §2.2）。
    /// </summary>
    [HttpPost("link")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "绑定 Target")]
    public async Task<TargetLinkResult> Link([FromBody] TargetLinkRequest request)
    {
        var connection = Require(request.NodeId);
        var targetId = request.TargetId ?? "";
        var action = string.IsNullOrWhiteSpace(request.Action) ? "begin" : request.Action!.Trim();

        // begin：码由主机自己显示，Node 那边没有可执行的动作。
        if(action == "begin")
            return new TargetLinkResult
            {
                Method = "pin",
                Phase = "awaiting-user",
                PinHint = "输入主机屏幕上显示的配对码",
            };

        // submit：把码写进配置；cancel / forget：把码清掉。
        var fieldId = string.IsNullOrWhiteSpace(request.FieldId) ? "ps5.pin" : request.FieldId!.Trim();
        var value = action == "submit" ? (request.Pin ?? "") : "";

        var ack = await connection.RequestAsync("target.config.set", new TargetConfigSetData
        {
            TargetId = targetId,
            Data = System.Text.Json.JsonSerializer.SerializeToElement(
                new Dictionary<string, object?> { [fieldId] = value }),
        }, CommandTimeout, HttpContext.RequestAborted);

        Require(ack);

        var result = ack.As<TargetConfigSetResult>() ?? new TargetConfigSetResult();
        if(result.Saved != true)
            throw new InvalidOperationException($"写入 {fieldId} 失败");

        return new TargetLinkResult
        {
            Method = "pin",
            Phase = action == "submit" ? "authorized" : "awaiting-user",
        };
    }

    /// <summary>唤醒/待机。唤醒是长操作：ack 只表示"指令已发出"，状态靠心跳传播。</summary>
    [HttpPost("power")]
    [SimApiAuth("admin")]
    [SimApiDoc("Target", "Target 电源")]
    public async Task<TargetPowerResult> Power([FromBody] TargetPowerRequest request)
    {
        var connection = Require(request.NodeId);

        var ack = await connection.RequestAsync("target.power", new TargetPowerData
        {
            TargetId = request.TargetId ?? "",
            Action = request.Action ?? "",
        }, CommandTimeout, HttpContext.RequestAborted);

        Require(ack);

        return ack.As<TargetPowerResult>() ?? new TargetPowerResult();
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────

    /// <summary>md5(guid) 当资源 id：够短、够随机、只含合法字符，能直接当文件名。</summary>
    private static string Md5Of(Guid value) =>
        Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(value.ToString("N")))).ToLowerInvariant();

    /// <summary>这条命令要发到哪条连接上。节点离线时什么都没有可发。</summary>
    private NodeWsConnection Require(string? nodeId)
    {
        ErrorWhen(string.IsNullOrWhiteSpace(nodeId), 400, "缺少节点");

        var connection = registry.Get(nodeId!);
        ErrorWhenNull(connection, 409, "节点不在线");

        return connection!;
    }

    /// <summary>
    /// 把节点的 refusal 变成一句能看懂的话。code 保留在正文里：那是排障时唯一
    /// 能和文档对上的东西（§11.1）。
    /// </summary>
    private static void Require(Envelope ack)
    {
        if (ack.Ok is true) return;

        var code = "";
        var message = "";
        if (ack.Err is { ValueKind: JsonValueKind.Object } err)
        {
            code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
            message = err.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
        }

        var status = code.EndsWith(".not_found", StringComparison.Ordinal) ? 404
            : code == NodeErrorCodes.ConfigInvalid ? 400
            : 409;

        Error(status, string.IsNullOrWhiteSpace(code)
            ? (string.IsNullOrWhiteSpace(message) ? "节点拒绝了这条命令" : message)
            : $"{message} ({code})");
    }
}

// ── REST 请求形状（协议消息见 Contracts.cs）────────────────────────────────────

public class TargetAddRequest
{
    public string? NodeId { get; set; }
    /// <summary>插件类型（node.json 的 plugins 里的名字）。</summary>
    public string? Type { get; set; }
    /// <summary>用户填的短 id：多实例插件必填，Node 拼成 `ps5-1` 这种。
    /// 同一个节点下不能重复。</summary>
    public string? Id { get; set; }
    /// <summary>显示在主机页上的名字。</summary>
    public string? Label { get; set; }
    /// <summary>实例配置，键是插件 --describe 里的字段 id。</summary>
    public JsonElement? Values { get; set; }
}

public class TargetRemoveRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
    /// <summary>false 时，有活动会话的 Target 会回 target.busy。</summary>
    public bool Force { get; set; }
}

public class TargetProbeRequest
{
    public string? NodeId { get; set; }
    /// <summary>空 = 这条连接上的全部 Target。</summary>
    public string[]? TargetIds { get; set; }
}

public class TargetConfigGetRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
}

public class TargetConfigSetRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
    public JsonElement? Values { get; set; }
}

public class TargetLinkRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
    /// <summary>begin | submit | cancel | forget。</summary>
    public string? Action { get; set; }
    public string? Pin { get; set; }
    /// <summary>配对码写进哪个配置字段。默认 `ps5.pin`。</summary>
    public string? FieldId { get; set; }
}

public class TargetRenameRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
    public string? Name { get; set; }
}

public class TargetPowerRequest
{
    public string? NodeId { get; set; }
    public string? TargetId { get; set; }
    /// <summary>必须在 target.power 里，否则回 target.power_unsupported。</summary>
    public string? Action { get; set; }
}









