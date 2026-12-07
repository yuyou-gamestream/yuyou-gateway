using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Communications;
using SimApi.Controllers;

namespace YuYou.Gateway.Controllers;

/// <summary>
/// 主机页，拆成三个互不阻塞的回答。
///
/// 一张卡片 = 一对 (nodeId, targetId)：一台机器可以下挂几张 Target（PS5、Xbox、
/// 本机桌面），每张都是能单独开一路会话的入口。
///
/// <c>list</c> 只读数据库，卡片出现的时间就是一次 SQLite 查询；<c>probe</c> 现场
/// 问节点每张 Target 现在什么状态，这才把 检测中 变成 在线/离线；<c>wallpaper</c>
/// 最后按需去拿卡片上的图，它最贵也最不着急。
/// </summary>
[Route("api/hosts")]
public class HostsController(YuyouDb db, NodeRegistryHelper registry, SessionHelper sessions,
                             WallpaperCacheHelper wallpapers)
    : GatewayControllerBase
{
    /// <summary>一次 target.probe 的预算。列表页同步做，不能等（§9.1）。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1200);

    /// <summary>抓屏 + 编码 + 分片传输一共 8 秒（§9.1）。</summary>
    private static readonly TimeSpan WallpaperTimeout = TimeSpan.FromSeconds(8);

    /// <summary>壁纸按 640 宽要：一张 JPEG，分片传输也只要两片。</summary>
    private const int WallpaperMaxWidth = 640;

    private const string Unknown = "unknown";
    private const string Online = "online";
    private const string Offline = "offline";

    /// <summary>
    /// Every host this user may stream, from what the gateway already knows.
    ///
    /// 这里不联系任何节点：卡片上有名字、地址和该节点上次报的 Target 列表就值得
    /// 立刻画出来；"这台机器现在醒着吗"是另一个问题，由 probe 单独回答。
    /// </summary>
    [SimApiAuth]
    [HttpPost("list")]
    [SimApiDoc("主机", "可见主机列表")]
    public HostItem[] List()
        => VisibleAccess()
            .GroupBy(entry => entry.Node.Id)
            .SelectMany(group => Cards(group.First().Node, group.ToArray(),
                                       StoredHello(group.First().Node),
                                       registry.Get(group.First().Node.Id)))
            .ToArray();


    /// <summary>
    /// Ends whatever this Target is streaming. Named by the session the node
    /// reported, not by the gateway's table — after a restart that table is empty
    /// while the node is still streaming, and that is when this is needed most.
    /// </summary>
    [SimApiAuth]
    [HttpPost("stop")]
    [SimApiDoc("主机", "结束这台机器的串流")]
    public async Task Stop([FromBody] NodeStopRequest request)
    {
        // 卡片只带网关 Id：节点和节点侧的 target 都由库里反查。
        ErrorWhen(string.IsNullOrWhiteSpace(request.Id), 400, "缺少资源");

        var row = await db.Targets.FirstOrDefaultAsync(t => t.Id == request.Id);
        ErrorWhenNull(row, 404, "资源不存在");

        ErrorWhen(!VisibleAccess().Any(entry => entry.Node.Id == row!.NodeId), 404, "节点不存在");

        // 这张卡现在有没有在串：有就停它，没有就是空操作。
        var session = sessions.FindByTarget(row!.NodeId, row.Target);
        if (session is null) return;

        await sessions.StopNodeStreamAsync(row.NodeId, session.SessionId, HttpContext.RequestAborted);
    }

    /// <summary>
    /// The picture on a Target's card: the machine's wallpaper, not a screenshot —
    /// a card should say which PC this is, not what happens to be open on it.
    ///
    /// 字节走 §7 的分片传输（控制通道单条消息只有 256 KB），按 (node, target)
    /// 缓存一分钟，因为节点出这张图要花约 400 ms 而它一个月才变一次。
    /// </summary>
    /// <summary>
    /// 卡片图：`&lt;img src="/api/hosts/image?id=…"&gt;` 直接能用。
    ///
    /// `id` 是**网关自己的** TargetEntity.Id；节点侧那个 target id 由这里反查，
    /// 所以同一个 `pc` 出现在两台机器上也不会拿错图。
    /// 匿名可访问（`<img>` 带不了 token）。
    ///
    /// **按 (节点, target) 缓存一分钟**：主机页一次要三张图，节点一张要几百毫秒
    /// （插件进程 + 桌面截图），不缓存的话每次刷新都是三路并发。并发是有上限的，
    /// 多出来的那一路会拿不到图 —— 表现就是"每次刷新总有一张卡片是空的"。
    /// </summary>
    [HttpGet("image")]
    public async Task<IActionResult> Image([FromQuery] string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) return NotFound();

        var row = await db.Targets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (row is null) return NotFound();

        var key = WallpaperCacheHelper.Key(row.NodeId, row.Target);
        if (wallpapers.GetImage(key) is { } cached)
            return File(cached.Bytes, cached.Mime);

        var connection = registry.Get(row.NodeId);
        if (connection is null) return NotFound();

        // 和节点说话用它自己的 target id。
        var reply = await connection.RequestBlobAsync("wallpaper",
                                                      new { targetId = row.Target, maxWidth = WallpaperMaxWidth },
                                                      WallpaperTimeout, ct);
        if (!reply.Ok || reply.Bytes is null)
        {
            // 没拿到也别把一张坏图塞进缓存：下一次刷新还有机会。
            return NotFound();
        }

        var mime = string.IsNullOrEmpty(reply.Mime) ? "image/jpeg" : reply.Mime;
        wallpapers.SetImage(key, reply.Bytes, mime);
        return File(reply.Bytes, mime);
    }

    private static IActionResult ImageFrom(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        if (comma < 0) return new NotFoundResult();

        var meta = dataUri[5..comma];                       // image/jpeg;base64
        var mime = meta.Split(';')[0];
        var bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
        return new FileContentResult(bytes, mime);
    }

    [SimApiAuth]
    [HttpPost("wallpaper")]
    [SimApiDoc("主机", "主机壁纸")]
    public async Task<WallpaperItem> Wallpaper([FromBody] WallpaperRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var nodeId = request.NodeId ?? "";
        var targetId = request.TargetId ?? "";
        ErrorWhen(string.IsNullOrWhiteSpace(nodeId), 400, "缺少节点");

        var access = VisibleAccess().FirstOrDefault(entry => entry.Node.Id == nodeId);
        ErrorWhen(access is null, 404, "节点不存在");

        var empty = new WallpaperItem { NodeId = nodeId, TargetId = targetId };

        // 还没报过 Target 的卡片（Pending）没有可问的对象。
        if (targetId.Length == 0) return empty;

        var target = FindTarget(access!.Node, targetId);

        // 不认识的 Target 不该让节点白跑一趟；upstream 没有桌面可截，同样直接拒绝
        // （§7 尺寸纪律）。两种都拒绝，但错误信息要能区分——"截不到"和"没这张卡"
        // 是两件事，混成一句就没法查了。
        ErrorWhen(target is null, 404, $"节点没有这张 Target：{targetId}");
        ErrorWhen(!target!.Thumbnail, 409, "这张 Target 不能截图（thumbnail:false）");

        var key = WallpaperCacheHelper.Key(nodeId, targetId);
        if (!request.Force && wallpapers.Get(key) is { } cached)
            return new WallpaperItem { NodeId = nodeId, TargetId = targetId, DataUri = cached };

        var connection = registry.Get(nodeId);
        if (connection is null) return empty;

        var reply = await connection.RequestBlobAsync("wallpaper",
                                                     new { targetId, maxWidth = WallpaperMaxWidth },
                                                     WallpaperTimeout, ct);
        if (!reply.Ok) return empty;

        var mime = string.IsNullOrEmpty(reply.Mime) ? "image/jpeg" : reply.Mime;
        var dataUri = $"data:{mime};base64,{Convert.ToBase64String(reply.Bytes!)}";
        wallpapers.Set(key, dataUri);

        return new WallpaperItem { NodeId = nodeId, TargetId = targetId, DataUri = dataUri };
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────

    /// <summary>The nodes this user may see, and with what role.</summary>
    /// <summary>一条授权：某台节点上的某个资源，以及这个用户能拿到的最高角色。</summary>
    /// <remarks><c>TargetId</c> 为空是迁移前的节点级授权，覆盖该节点的所有资源。</remarks>
    private sealed record NodeAccess(NodeEntity Node, string TargetId, ViewerRole Role);

    /// <summary>The targets this user may see, one entry per grant.</summary>
    private List<NodeAccess> VisibleAccess()
    {
        var userId = LoginInfo.Id;

        var nodes = db.Nodes.OrderBy(n => n.Hostname).ToArray();
        if (IsAdmin) return nodes.Select(node => new NodeAccess(node, "", ViewerRole.Full)).ToList();

        var permissions = db.Permissions.Where(p => p.UserId == userId).ToArray();
        return nodes
            .SelectMany(node => permissions
                .Where(p => p.NodeId == node.Id)
                .Select(p => new NodeAccess(node, p.TargetId, p.MaxRole)))
            .ToList();
    }

    /// <summary>One card per Target the user may see, or a single placeholder when
    /// the node has not reported any yet — a card that exists but is still filling
    /// in beats an empty page.</summary>
    private IEnumerable<HostItem> Cards(NodeEntity node, NodeAccess[] accesses, HelloData? hello,
                                        NodeWsConnection? connection)
    {
        // 在线：用连接上的实时状态。离线：从网关库里的资源清单读 —— Node 不再
        // 上报名字，库里那份才是权威（hello 只给 {id,state,info}）。
        // 两种情况下卡片都只报 Target 自己的状态：节点在不在线不在这张列表里。
        var targets = connection?.LiveTargets() ?? StoredTargets(node);

        // 授权是逐资源给的：没被授权的那一张卡根本不该出现在这里。
        // 空 TargetId 是迁移前的节点级授权，覆盖整台节点。
        // 名字只在网关库里：在线时 Node 报的那份没有名字，得用库里的补上。
        // 名字和网关 Id 都在库里；键是 (NodeId, Target)，因为 Node 的 target id
        // 只在节点内唯一（每台机器都有 pc / fake）。
        //
        // 但库里可能存在**同名的键**：历史数据里躺过 Target 为空的占位行（早期
        // 重命名接口的产物，见 NodeRegistryHelper 里的修复）。`ToDictionary` 碰到
        // 重复键会直接抛，整张主机页 500 —— 一张卡片的问题不该让页面打不开。
        // 所以这里跳过空 Target，重复的取第一条。
        var storedRows = db.Targets.Where(t => t.NodeId == node.Id).ToArray();
        var stored = storedRows
            .Where(t => !string.IsNullOrWhiteSpace(t.Target))
            .GroupBy(t => t.Target)
            .ToDictionary(g => g.Key, g => g.First());

        var storedNames = stored.ToDictionary(row => row.Key, row => row.Value.Name);
        var gatewayIds = stored.ToDictionary(row => row.Key, row => row.Value.Id);

        string LabelOf(string targetId) =>
            storedNames.TryGetValue(targetId, out var named) && !string.IsNullOrWhiteSpace(named)
                ? named
                : targetId;

        string IdOf(string targetId) =>
            gatewayIds.TryGetValue(targetId, out var gid) ? gid : targetId;

        bool Granted(string targetId, out ViewerRole role)
        {
            foreach (var access in accesses)
            {
                if (access.TargetId.Length == 0 || access.TargetId == targetId)
                {
                    role = access.Role;
                    return true;
                }
            }

            role = ViewerRole.Viewer;
            return false;
        }

        // 主机页的每一张卡都是一个资源。节点还没有任何资源时，这里什么都不该出现
        // ——节点本身在「节点」页有一行，不该跑到主机页来占位。
        if (targets is null || targets.Length == 0) yield break;

        foreach (var target in targets)
        {
            if (!Granted(target.Id, out var role)) continue;

            yield return new HostItem
            {
                // 卡片暴露网关 Id：Node 的 target id 只在网关内部用来和节点说话。
                Id = IdOf(target.Id),
                // state 说的是**这张 Target** 自己的状态（空闲 / 占用中 / 唤醒中…）。
                // 节点在不在线不进主机列表：那是「节点」页的事。混进来只会让人看到
                // 一张写着"空闲"、悬停却说"节点离线"的卡片，不知道信哪个。
                // 真点下去而节点不在线，启动会带着明确原因失败。
                State = string.IsNullOrEmpty(target.State) ? "idle" : target.State,
                StateDetail = target.StateDetail,
                SessionId = target.SessionId,
                VideoMode = target.Video?.Mode ?? "",
                Name = LabelOf(target.Id),
                Permission = role,
                // 卡片图走 URL：web 只需要 <img src>，不用再带 nodeId 去换 data URI。
                // 给完整地址：卡片图是 <img src>，页面可能来自另一个源（5173）。
                Image = $"{Request.Scheme}://{Request.Host}/api/hosts/image" +
                        $"?id={Uri.EscapeDataString(IdOf(target.Id))}",
            };
        }
    }

    /// <summary>
    /// Finds a Target from the live connection first, then from the stored hello.
    /// Null when the node has never told us about it.
    /// </summary>
    private TargetDto? FindTarget(NodeEntity node, string targetId)
    {
        var live = registry.Get(node.Id)?.LiveTargets().FirstOrDefault(t => t.Id == targetId);
        if (live is not null) return live;

        return StoredHello(node)?.Targets.FirstOrDefault(t => t.Id == targetId);
    }

    /// <summary>What this node last reported, as saved on its last hello or probe.</summary>
    /// <summary>离线节点也列出资源：清单在库里，名字也在库里。</summary>
    private TargetDto[] StoredTargets(NodeEntity node)
    {
        return db.Targets.Where(t => t.NodeId == node.Id).ToArray()
            // 空 Target 是历史占位行（见 NodeRegistryHelper 的修复），不是资源；
            // 同一个 Target 有多行时取第一条。
            .Where(row => !string.IsNullOrWhiteSpace(row.Target))
            .GroupBy(row => row.Target)
            .Select(group => group.First())
            .Select(row => new TargetDto
            {
                // 键一律用**节点侧的 target id**：名字、网关 Id、授权都按它对齐。
                // 这里是网关自己的 row.Id 的话，离线时卡片会拿一串 guid 当名字。
                Id = row.Target,
                Label = string.IsNullOrWhiteSpace(row.Name) ? row.Target : row.Name,
                // 节点不在线时不说"离线"：主机列表不报节点状态，卡片就是不知道。
                State = Unknown,
                Info = string.IsNullOrEmpty(row.Info)
                           ? null
                           : JsonSerializer.Deserialize<JsonElement>(row.Info, EnvelopeExtensions.Json),
            })
            .ToArray();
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















