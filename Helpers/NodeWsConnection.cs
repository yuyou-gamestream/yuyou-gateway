using System.Security.Cryptography;
using System.Threading.Channels;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace YuYou.Gateway.Helpers;

/// <summary>一条节点连接：收 hello / 心跳 / 应答，发请求与事件。</summary>
public sealed class NodeWsConnection : INodeConnection
{
    public const int CloseNormal = 1000;
    public const int CloseDraining = 1001;
    public const int CloseTokenRevoked = 1008;
    public const int CloseSuperseded = 4001;

    /// <summary>
    /// 这条连接上同时允许几个分片传输。
    /// </summary>
    /// <remarks>
    /// 原来写死 2 —— 主机页一次要画三张卡片，第三个请求就撞上限：网关回 NotFound，
    /// 浏览器那张 `<img>` 直接坏掉，表现是"每次刷新总有一张卡片是空的"。
    /// 分片本身是排队走的（一条 WS），上限只是防"一次塞几十个"，不该卡住一张列表页。
    /// </remarks>
    private const int MaxConcurrentBlobs = 8;
    private const int OutboxCapacity = 4096;

    private readonly WebSocket _socket;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, TargetStateData> _targetStates = new();

    private long _lastInboundTicks = DateTime.UtcNow.Ticks;
    private volatile bool _welcomed;
    private volatile bool _open = true;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new();
    private readonly ConcurrentDictionary<string, BlobSink> _blobs = new();
    private readonly Channel<string> _outbox = Channel.CreateBounded<string>(
        new BoundedChannelOptions(OutboxCapacity) { SingleReader = true });

    /// <summary>这条连接的对端 IP（网关看到的地址，不是节点自报的）。</summary>
    public string RemoteIp { get; }

    public NodeWsConnection(WebSocket socket, string nodeId, bool approved, ILogger log,
                            string remoteIp = "")
    {
        _socket = socket;
        _log = log;
        NodeId = nodeId;
        Approved = approved;
        RemoteIp = remoteIp;
    }


    public string NodeId { get; }

    public NodeCaps Caps { get; set; } = NodeCaps.Empty;

    /// <summary>最后一次 hello 的原文：插件菜单、显示器、GPU 都从这里取。</summary>
    public HelloData? Hello { get; set; }

    public bool Approved { get; set; }

    public bool IsOpen => _open && _socket.State == WebSocketState.Open;

    /// <summary>心跳间隔，由 welcome 告知节点；判离线也是它的 3 倍。</summary>
    public int HeartbeatSec { get; set; } = 5;

    /// <summary>Gateway 的版本号，welcome 里带给节点，日志里对得上。</summary>
    public string GatewayVersion { get; init; } = "0.0.0";

    /// <summary>hello 之后要回给节点的 resume 列表（Gateway 重启过才知道该保留哪几路）。
    /// 判据是 hello 自己报的 targets，所以把 targets 一起传出去。</summary>
    public Func<TargetDto[], CancellationToken, Task<ResumeDto?>>? ResumeProvider { get; set; }

    /// <summary>读到 hello：注册表拿它写库、更新注册状态。</summary>
    public event Action<NodeWsConnection, HelloData>? HelloReceived;

    /// <summary>这条连接没了（对端关闭、死链、被新连接顶掉都算一次）。</summary>
    public event Action<NodeWsConnection, string>? Disconnected;

    public event Action<INodeConnection, Envelope>? EventReceived;

    /// <summary>心跳带来的 Target 现况：比 hello 新，比探针旧。卡片先看这个。</summary>
    public TargetStateData[] TargetStates => _targetStates.Values.ToArray();

    /// <summary>hello 的 Target 列表，叠加最近一次心跳的状态。</summary>
    public TargetDto[] LiveTargets()
    {
        foreach (var target in Caps.Targets)
        {
            if (!_targetStates.TryGetValue(target.Id, out var state)) continue;
            target.State = state.State;
            target.StateDetail = state.StateDetail;
            target.SessionId = state.SessionId;
        }

        return Caps.Targets;
    }

    // ── 收发 ──────────────────────────────────────────────────────────────────

    public async Task SendAsync(string type, object? data, CancellationToken ct = default)
    {
        // 队列满说明对端已经不读了；这里不阻塞调用方，也不 throw 到业务代码里。
        if (!TrySend(type, data, null))
            _log.LogDebug("node {NodeId}: dropped event {Type} (queue full or closing)", NodeId, type);

        await Task.CompletedTask;
    }

    public async Task<Envelope> RequestAsync(string type, object? data, TimeSpan timeout,
                                             CancellationToken ct = default)
    {
        var id = NewId();
        using var deadline = LinkedDeadline(ct, timeout);

        try
        {
            return await AwaitAckAsync(id, type, data, deadline.Token);
        }
        catch (OperationCanceledException)
        {
            return Failure(id, NodeErrorCodes.Timeout,
                           $"节点在 {timeout.TotalMilliseconds:N0} ms 内没有应答");
        }
    }

    public async Task<BlobReply> RequestBlobAsync(string type, object? data, TimeSpan timeout,
                                                  CancellationToken ct = default)
    {
        var id = NewId();

        if (_blobs.Count >= MaxConcurrentBlobs)
            return new BlobReply(Failure(id, NodeErrorCodes.Busy, "这条连接上已经有 2 个分片传输在跑"),
                                 null, "");

        using var deadline = LinkedDeadline(ct, timeout);
        var sink = new BlobSink(MaxBlobBytes);
        _blobs[id] = sink;

        try
        {
            var ack = await AwaitAckAsync(id, type, data, deadline.Token);
            if (ack.Ok is not true)
                return new BlobReply(ack, null, "");

            var blob = ack.As<BlobAckData>()?.Blob;
            if (blob is null)
            {
                // 没有 blob 描述就没有分片可等。不去猜"是不是它把字节塞在 ack 里
                // 了"：那是删掉 HTTP 之前的老形状，现在不该再出现。
                return new BlobReply(ack, null, "");
            }

            var payload = await sink.Done.Task.WaitAsync(deadline.Token);
            if (payload.Bytes is null)
                return new BlobReply(Failure(id, payload.Code, payload.Message), null, "");

            return new BlobReply(ack, payload.Bytes, blob.Mime);
        }
        catch (OperationCanceledException)
        {
            return new BlobReply(Failure(id, NodeErrorCodes.Timeout,
                                         $"节点在 {timeout.TotalMilliseconds:N0} ms 内没有传完"),
                                 null, "");
        }
        finally
        {
            _blobs.TryRemove(id, out _);
        }
    }

    private async Task<Envelope> AwaitAckAsync(string id, string type, object? data, CancellationToken ct)
    {
        var pending = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;

        try
        {
            if (!TrySend(type, data, id))
                return Failure(id, NodeErrorCodes.Unreachable, "连接已关闭");

            return await pending.Task.WaitAsync(ct);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private bool TrySend(string type, object? data, string? id)
    {
        if (!_open) return false;

        var text = JsonSerializer.Serialize(new
        {
            v = 1,
            id,
            t = type,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data,
        }, EnvelopeExtensions.Json);

        return _outbox.Writer.TryWrite(text);
    }

    private static CancellationTokenSource LinkedDeadline(CancellationToken ct, TimeSpan timeout)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero) deadline.CancelAfter(timeout);
        return deadline;
    }

    private static string NewId() => Guid.NewGuid().ToString("n");

    private static Envelope Failure(string id, string code, string message) => new()
    {
        Id = id,
        Type = "ack",
        Ok = false,
        Err = JsonSerializer.SerializeToElement(new { code, msg = message }, EnvelopeExtensions.Json),
    };

    private int MaxBlobBytes
        => Caps.Capabilities.MaxBlobBytes > 0 ? Caps.Capabilities.MaxBlobBytes : 4 * 1024 * 1024;

    // ── 读循环 ────────────────────────────────────────────────────────────────

    /// <summary>一直读到对端关闭或取消。返回时这条连接已经判死。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;

        var writer = Task.Run(() => WriteLoopAsync(token), CancellationToken.None);
        var watchdog = WatchdogAsync(token);
        var reason = "socket closed";

        try
        {
            while (_socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                // 一条消息可能跨多帧（SDP 经常被拆开），所以按 EndOfMessage 拼装。
                var text = await WsUtil.ReceiveTextAsync(_socket, token);
                if (text is null) break;

                Dispatch(text);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
        }
        catch (WebSocketException ex)
        {
            reason = ex.Message;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            _log.LogWarning("node {NodeId}: read loop stopped: {Message}", NodeId, ex.Message);
        }
        finally
        {
            MarkClosed(reason);
            _outbox.Writer.TryComplete();

            try { await writer.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch { /* the socket is already gone; nothing to flush */ }

            await watchdog;

            _log.LogInformation("node {NodeId}: connection closed ({Reason})", NodeId, reason);
            Disconnected?.Invoke(this, reason);
        }
    }

    /// <summary>解析 + 派发。耗时的事一律交出去，这条线程只负责"别堵"。</summary>
    private void Dispatch(string text)
    {
        Interlocked.Exchange(ref _lastInboundTicks, DateTime.UtcNow.Ticks);

        var envelope = WsUtil.Parse(text);
        if (envelope is null)
        {
            _log.LogWarning("node {NodeId}: unparsable message dropped", NodeId);
            return;
        }

        switch (envelope.Type)
        {
            case "ack":
                Complete(envelope);
                return;
            case "hello":
                _ = OnHelloAsync(envelope);
                return;
            case "heartbeat":
                OnHeartbeat(envelope);
                return;
            case "heartbeat.ack":
            case "welcome":
                // Gateway 自己发的东西被回显，或者对端的心跳回执：读到就是活着的证据。
                return;
            case "blob.chunk":
            case "blob.end":
            case "blob.abort":
                OnBlob(envelope);
                return;
        }

        // 带 id 的未知请求必须回一句，否则对端要等满整个超时（§3）。
        if (!string.IsNullOrEmpty(envelope.Id))
        {
            _log.LogWarning("node {NodeId}: unknown request {Type} answered with {Code}",
                            NodeId, envelope.Type, NodeErrorCodes.UnknownType);
            TrySendRaw(envelope.Id.Err(NodeErrorCodes.UnknownType, $"unknown request {envelope.Type}"));
            return;
        }

        // 未知事件必须忽略（没有 id 可回），已知事件立刻交给上层。
        EventReceived?.Invoke(this, envelope);
    }

    private bool TrySendRaw(string text) => _open && _outbox.Writer.TryWrite(text);

    private void Complete(Envelope envelope)
    {
        if (string.IsNullOrEmpty(envelope.Id)) return;
        if (_pending.TryRemove(envelope.Id, out var pending)) pending.TrySetResult(envelope);
    }

    private void OnHeartbeat(Envelope envelope)
    {
        var data = envelope.As<HeartbeatData>();
        if (data is not null)
            foreach (var target in data.Targets)
                _targetStates[target.Id] = target;

        // 每条心跳都回：半开的 TCP 正是"发成功、对方没收到"，只靠发送成功判断
        // 链路，节点会以为自己活着直到写缓冲满（§4.5）。
        _ = SendAsync("heartbeat.ack", new HeartbeatAckData
        {
            ServerTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Seq = data?.Seq ?? 0,
        }, CancellationToken.None);
    }

    private async Task OnHelloAsync(Envelope envelope)
    {
        var hello = envelope.As<HelloData>();
            Hello = hello;
        if (hello is null)
        {
            _log.LogWarning("node {NodeId}: hello without data dropped", NodeId);
            return;
        }

        Caps = NodeCaps.FromHello(hello);
        _targetStates.Clear();
        foreach (var target in hello.Targets)
            _targetStates[target.Id] = new TargetStateData
            {
                Id = target.Id,
                State = target.State,
                StateDetail = target.StateDetail,
                SessionId = target.SessionId,
            };

        // hello 是事件，处理它的仍然是本类（写注册表 + 入库），但真的写库在一个
        // 共享的 scope 里做，这里不等 —— 读循环的下一步可能就是心跳。
        try
        {
            HelloReceived?.Invoke(this, hello);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "node {NodeId}: hello handling failed", NodeId);
        }

        if (_welcomed) return;
        _welcomed = true;

        ResumeDto? resume = null;
        try
        {
            if (ResumeProvider is not null) resume = await ResumeProvider(hello.Targets, _cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("node {NodeId}: cannot build resume list: {Message}", NodeId, ex.Message);
        }

        var caps = Caps.Capabilities;
        await SendAsync("welcome", new WelcomeData
        {
            NodeId = NodeId,
            Approved = Approved,
            HeartbeatSec = HeartbeatSec,
            GatewayVersion = GatewayVersion,
            Limits = new WelcomeLimits
            {
                MaxSessions = Math.Max(1, caps.MaxSessions),
                MaxViewersPerSession = Math.Max(1, caps.MaxViewersPerSession),
                MaxInFlight = 8,
                MaxMessageBytes = WsUtil.MaxMessageBytes,
            },
            Resume = resume is { Sessions.Length: > 0 } ? resume : null,
        }, CancellationToken.None);

        _log.LogInformation(
            "node {NodeId}: hello {NodeVersion} from {Hostname}, {Targets} target(s), approved={Approved}",
            NodeId, hello.NodeVersion, hello.Hostname, hello.Targets.Length, Approved);
    }

    private void OnBlob(Envelope envelope)
    {
        switch (envelope.Type)
        {
            case "blob.chunk":
            {
                var chunk = envelope.As<BlobChunkData>();
                if (chunk is null || !_blobs.TryGetValue(chunk.Id, out var sink)) return;

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(chunk.Data);
                }
                catch (FormatException)
                {
                    _blobs.TryRemove(chunk.Id, out _);
                    sink.Done.TrySetResult(new BlobRead(null, NodeErrorCodes.SnapshotFailed,
                                                        "分片不是合法的 base64"));
                    return;
                }

                if (!sink.Append(bytes))
                {
                    _blobs.TryRemove(chunk.Id, out _);
                    sink.Done.TrySetResult(new BlobRead(null, NodeErrorCodes.TooLarge,
                                                        $"超过 {MaxBlobBytes} 字节上限"));
                }

                return;
            }
            case "blob.end":
            {
                var end = envelope.As<BlobEndData>();
                if (end is null || !_blobs.TryRemove(end.Id, out var sink)) return;

                var bytes = sink.Bytes;
                if (!string.IsNullOrEmpty(end.Sha256))
                {
                    var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if (!string.Equals(actual, end.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        sink.Done.TrySetResult(new BlobRead(null, NodeErrorCodes.SnapshotFailed,
                                                            "分片校验和不一致"));
                        return;
                    }
                }

                sink.Done.TrySetResult(new BlobRead(bytes, "", ""));
                return;
            }
            case "blob.abort":
            {
                var abort = envelope.As<BlobAbortData>();
                if (abort is null || !_blobs.TryRemove(abort.Id, out var sink)) return;

                sink.Done.TrySetResult(new BlobRead(null,
                    string.IsNullOrEmpty(abort.Code) ? NodeErrorCodes.SnapshotFailed : abort.Code,
                    abort.Msg));
                return;
            }
        }
    }

    // ── 写 ────────────────────────────────────────────────────────────────────

    /// <summary>唯一的写者。队列是有界的：迟到的 signal.ice 比不到更糟（§9.4）。</summary>
    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _outbox.Reader.WaitToReadAsync(ct))
            {
                while (_outbox.Reader.TryRead(out var text))
                {
                    if (_socket.State != WebSocketState.Open) return;

                    var bytes = Encoding.UTF8.GetBytes(text);
                    await _writeLock.WaitAsync(ct);
                    try
                    {
                        await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
                    }
                    finally
                    {
                        _writeLock.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            _log.LogInformation("node {NodeId}: write failed: {Message}", NodeId, ex.Message);
        }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);

                var silence = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastInboundTicks),
                                                             DateTimeKind.Utc);
                if (silence <= TimeSpan.FromSeconds(3 * Math.Max(1, HeartbeatSec))) continue;

                _log.LogWarning(
                    "node {NodeId}: no heartbeat for {Seconds:N0} s — treating it as offline",
                    NodeId, silence.TotalSeconds);

                await CloseAsync("heartbeat timeout", CloseDraining);
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task CloseAsync(string reason, int code = CloseNormal)
    {
        if (!_open) return;

        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                if (await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)))
                {
                    try
                    {
                        // reason 最长 123 字节，长了自己截断，别让它变成异常。
                        var text = reason.Length > 100 ? reason[..100] : reason;
                        await _socket.CloseOutputAsync((WebSocketCloseStatus)code, text,
                                                       CancellationToken.None);
                    }
                    finally
                    {
                        _writeLock.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug("node {NodeId}: close({Code}) failed: {Message}", NodeId, code, ex.Message);
        }
        finally
        {
            MarkClosed(reason);
        }
    }

    /// <summary>判死一次：等待中的请求全部拿到 node.unreachable，读循环跟着退出。</summary>
    private void MarkClosed(string reason)
    {
        if (!_open) return;
        _open = false;

        foreach (var (id, pending) in _pending)
        {
            _pending.TryRemove(id, out _);
            pending.TrySetResult(Failure(id, NodeErrorCodes.Unreachable, $"连接已断开：{reason}"));
        }

        foreach (var (id, sink) in _blobs)
        {
            _blobs.TryRemove(id, out _);
            sink.Done.TrySetResult(new BlobRead(null, NodeErrorCodes.Unreachable, $"连接已断开：{reason}"));
        }

        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // ── 分片拼装 ──────────────────────────────────────────────────────────────

    private sealed record BlobRead(byte[]? Bytes, string Code, string Message);

    private sealed class BlobSink(int maxBytes)
    {
        private readonly MemoryStream _buffer = new();

        public TaskCompletionSource<BlobRead> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Append(byte[] data)
        {
            if (_buffer.Length + data.Length > maxBytes) return false;
            _buffer.Write(data);
            return true;
        }

        public byte[] Bytes => _buffer.ToArray();
    }
}


