using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// 当前连着 Gateway 的 Node，以及它们最后报的是什么。
///
/// 这张表就是"这个节点在线"的定义：Node 只主动出站连接，所以一条活的 WS 就是
/// 全部 —— 没有轮询，也没有"拨号失败"这种状态。断线时这里先摘掉，再通知会话层。
/// </summary>
public sealed class NodeRegistryHelper(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<NodeRegistryHelper> log)
{
    private readonly ConcurrentDictionary<string, NodeWsConnection> _connections = new();

    /// <summary>事件（无 id 的信封）读到就往这儿送，不再等某个请求捎回来。</summary>
    public Action<INodeConnection, Envelope>? EventSink { get; set; }

    /// <summary>节点掉线：挂在它上面的会话都得收掉。</summary>
    public event Action<string>? NodeOffline;

    /// <summary>Takes ownership of a freshly accepted socket. Same nodeId = new wins.</summary>
    public NodeWsConnection Attach(NodeWsConnection connection)
    {
        connection.EventReceived += (sender, envelope) => EventSink?.Invoke(sender, envelope);
        connection.HelloReceived += (sender, hello) => _ = ApplyHelloAsync(sender, hello);
        connection.Disconnected += (sender, reason) => OnDisconnected(sender, reason);

        // 同一节点已有活连接：新连接胜，旧连接以 4001 关掉。旧的那条十有八九是
        // 僵尸（NAT 换映射、休眠唤醒、进程重启但 TCP 没 FIN）；"拒绝新连接"会让
        // 节点永久卡死到人工干预（§4.4）。
        if (_connections.TryGetValue(connection.NodeId, out var previous)
            && !ReferenceEquals(previous, connection))
        {
            log.LogInformation("node {NodeId}: replaced by a new connection", connection.NodeId);
            _ = previous.CloseAsync("superseded by a new connection", NodeWsConnection.CloseSuperseded);
        }

        _connections[connection.NodeId] = connection;
        return connection;
    }

    public NodeWsConnection? Get(string nodeId)
        => _connections.TryGetValue(nodeId, out var connection) && connection.IsOpen ? connection : null;

    public bool IsOnline(string nodeId) => Get(nodeId) is not null;

    public IReadOnlyCollection<NodeWsConnection> All => _connections.Values.ToArray();

    /// <summary>主动断开（换 token、删节点时用）。</summary>
    public void Detach(string nodeId, string reason = "detached",
                       int code = NodeWsConnection.CloseTokenRevoked)
    {
        if (!_connections.TryGetValue(nodeId, out var connection)) return;
        _ = connection.CloseAsync(reason, code);
    }

    /// <summary>
    /// 准入 + 认身份。
    ///
    /// **准入**：所有节点共用一个 token（`Node:Token`），这里做一次常数时间比较。
    /// **身份**：节点在握手时带 `X-Node-Id`（现在填的是 hostname）。第一次见到的
    /// 标识直接登记 —— 这就是"不用先在网关上添加节点"。
    ///
    /// 名字留空，等它发 hello 时用 hostname 填（`ApplyHelloAsync`）。
    /// </summary>
    public async Task<NodeEntity?> AuthenticateAsync(string token, string nodeKey, CancellationToken ct)
    {
        if (!Admit(token)) return null;
        if (!IsValidKey(nodeKey)) return null;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();

        // 身份就是主键：节点自报的 id 落在 Id 上，没有第二列来"对应"它。
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeKey, ct);
        if (node is not null) return node;

        // 第一次连上来即登记：内网部署里，"知道准入 token"就是准入条件。
        node = new NodeEntity { Id = nodeKey, LastSeenAt = DateTime.UtcNow };

        db.Nodes.Add(node);

        try
        {
            await db.SaveChangesAsync(ct);
            log.LogInformation("node \"{Key}\" registered on first connect", nodeKey);
            return node;
        }
        catch (DbUpdateException)
        {
            // 两条连接同时撞进来：另一个先建了。重查一次，用它。
            db.Entry(node).State = EntityState.Detached;
            return await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeKey, ct);
        }
    }

    /// <summary>
    /// 这个 token 能进来吗。空配置 = 谁都进不来（并告警），而不是"谁都进得来"。
    ///
    /// 读的是 `Node:Token`（所有节点共用的准入 token），不是某个节点的凭据 ——
    /// 节点身份在 `X-Node-Id` 里。
    /// </summary>
    private bool Admit(string token)
    {
        var expected = configuration["Node:Token"] ?? "";
        if (string.IsNullOrEmpty(expected))
        {
            log.LogWarning("Node:Token 没有配置 —— 所有节点连接都会被拒绝");
            return false;
        }

        if (string.IsNullOrEmpty(token)) return false;

        var left = Encoding.UTF8.GetBytes(token);
        var right = Encoding.UTF8.GetBytes(expected);

        // 长度不同也要走完一次比较，别让时间差透露"差几个字符"。
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    /// <summary>
    /// 标识的字符集收窄到能在日志、文件名、URL 里安全出现的范围。
    /// 它是节点自己报的，不能当成可信输入直接落库和查库。
    /// </summary>
    private static bool IsValidKey(string nodeKey)
    {
        if (string.IsNullOrWhiteSpace(nodeKey) || nodeKey.Length > 64) return false;

        foreach (var c in nodeKey)
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')) return false;

        return true;
    }

    /// <summary>hello：写注册表（内存）并入库。走全量覆盖，不做增量。</summary>
    private async Task ApplyHelloAsync(NodeWsConnection connection, HelloData hello)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();

            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == connection.NodeId);
            if (node is null) return;

            // IP 只从连接读：节点自报的地址可能是内网/回环，不可信。
            if(!string.IsNullOrWhiteSpace(connection.RemoteIp)) node.Ip = connection.RemoteIp;
            node.Hostname = hello.Hostname;
            node.Os = hello.Os;
            node.Version = hello.NodeVersion;
            node.LastSeenAt = DateTime.UtcNow;

            // 先修历史遗留的"半成品行"。
            //
            // 早先的重命名接口按**网关 Id** 去找行，而前端传的是节点侧的 target id，
            // 于是找不到 → 建了一行 Target 为空的占位（Id 填的正是节点侧的 id）。
            // 这种行有两个后果：主机页取列表时 `ToDictionary(t => t.Target)` 撞重复键，
            // 整页 500（"改个名字列表就打不开了"）；以及节点页显示的名字和主机页
            // 用的根本不是同一行。这里把名字搬回真正的那一行，再把占位删掉。
            {
                var known = hello.Targets
                    .Select(t => t.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToHashSet(StringComparer.Ordinal);

                var existing = await db.Targets.Where(t => t.NodeId == node.Id).ToListAsync();
                foreach (var placeholder in existing
                             .Where(r => string.IsNullOrWhiteSpace(r.Target) && known.Contains(r.Id))
                             .ToArray())
                {
                    var real = existing.FirstOrDefault(r => !ReferenceEquals(r, placeholder)
                                                            && r.Target == placeholder.Id);
                    if (real is null)
                    {
                        // 没有真正的行：它就是那一行，补上 Target 即可。
                        placeholder.Target = placeholder.Id;
                        log.LogInformation("node {NodeId}: repaired placeholder row for target {Target}",
                                           node.Id, placeholder.Id);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(real.Name)) real.Name = placeholder.Name;
                        db.Targets.Remove(placeholder);
                        existing.Remove(placeholder);
                        log.LogInformation("node {NodeId}: merged placeholder row into target {Target}",
                                           node.Id, real.Target);
                    }
                }
            }

            // 资源清单归网关库：hello 里每个 target 只有 {id, state, info}。
            // 名字是网关自己的事，库里已有的那份不动。
            foreach (var target in hello.Targets)
            {
                if (string.IsNullOrWhiteSpace(target.Id)) continue;

                // 键是 (NodeId, Target)：同一个 id 会出现在多台机器上。
                var row = await db.Targets.FirstOrDefaultAsync(
                    r => r.NodeId == node.Id && r.Target == target.Id);
                if (row is null)
                {
                    row = new TargetEntity
                    {
                        Id = Guid.NewGuid().ToString("n"),
                        NodeId = node.Id,
                        Target = target.Id,
                    };
                    db.Targets.Add(row);
                }

                if (target.Info is not null)
                    row.Info = JsonSerializer.Serialize(target.Info, EnvelopeExtensions.Json);
            }

            await db.SaveChangesAsync();

            // 孤儿清理：这次 hello 没报的 id，就是这个节点上已经没有的资源。
            //
            // 只有 hello 会走到这里（连接建立的那一刻），所以**节点离线时不会跑** ——
            // 否则一次断线就会把整张清单清空，而那正好是"离线仍可见"要保的东西。
            var reported = hello.Targets
                .Select(t => t.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);

            var rows = await db.Targets.Where(t => t.NodeId == node.Id).ToListAsync();
            var orphans = rows.Where(row => !reported.Contains(row.Target)).ToList();

            if (orphans.Count > 0)
            {
                db.Targets.RemoveRange(orphans);
                await db.SaveChangesAsync();
                log.LogInformation("node {NodeId}: {Count} orphaned target(s) removed",
                                   node.Id, orphans.Count);
            }
            log.LogInformation("node {NodeId}: {Hostname} ({Ip}) — {Count} target(s)",
                               node.Id, node.Hostname, hello.Ip, hello.Targets.Length);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "node {NodeId}: cannot store hello", connection.NodeId);
        }
    }

    private void OnDisconnected(NodeWsConnection connection, string reason)
    {
        // 只摘自己那条：新连接顶掉旧连接时，旧的这里会晚一步到达。
        if (!_connections.TryRemove(new KeyValuePair<string, NodeWsConnection>(connection.NodeId, connection)))
            return;

        log.LogInformation("node {NodeId} is offline: {Reason}", connection.NodeId, reason);

        NodeOffline?.Invoke(connection.NodeId);
        _ = MarkOfflineAsync(connection.NodeId);
    }

    private async Task MarkOfflineAsync(string nodeId)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();

            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId);
            if (node is null) return;

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogWarning("node {NodeId}: cannot mark it offline: {Message}", nodeId, ex.Message);
        }
    }
}




