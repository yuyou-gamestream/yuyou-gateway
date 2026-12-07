using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>一次分片传输的结果：ack 信封 + 拼好的字节。</summary>
/// <param name="Ack">节点对请求本身的应答。分片中途失败时这里是合成的失败信封。</param>
/// <param name="Bytes">拼装并校验过的原始字节；失败时 null。</param>
/// <param name="Mime">ack 里声明的媒体类型，例如 image/jpeg。</param>
public sealed record BlobReply(Envelope Ack, byte[]? Bytes, string Mime)
{
    public bool Ok => Ack.Ok is true && Bytes is not null;
}

/// <summary>
/// What the rest of the gateway is allowed to know about a node.
///
/// Business code depends on this, never on how the bytes travel — which is what
/// makes the transport a detail of one implementation file.
/// </summary>
public interface INodeConnection
{
    string NodeId { get; }
    NodeCaps Caps { get; }
    bool Approved { get; }
    bool IsOpen { get; }

    /// <summary>Fire and forget. Never blocks the caller on the socket.</summary>
    Task SendAsync(string type, object? data, CancellationToken ct = default);

    /// <summary>Correlated request: resolves when the node acknowledges the id.</summary>
    Task<Envelope> RequestAsync(string type, object? data, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>
    /// 请求的应答不走 data，而是走 §7 的分片流（wallpaper / snapshot）：ack 里带
    /// 一句 blob 描述，字节随后由 blob.chunk / blob.end 送上来。
    /// </summary>
    Task<BlobReply> RequestBlobAsync(string type, object? data, TimeSpan timeout,
                                     CancellationToken ct = default);

    /// <summary>Raised for every event the node sent (no id) that the connection
    /// itself does not consume.</summary>
    event Action<INodeConnection, Envelope>? EventReceived;

    /// <summary>Closes the socket. <paramref name="code"/> is a §11.2 close code:
    /// 1000 normal, 4001 superseded, 1008 token revoked.</summary>
    Task CloseAsync(string reason, int code = 1000);
}
