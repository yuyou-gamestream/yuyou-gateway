using System.Collections.Concurrent;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// Wallpapers, held for a minute, keyed by "nodeId/targetId" — the same node can
/// offer several Targets and each card wears its own picture.
///
/// Asking a node for its wallpaper costs it a GDI+ startup, a full-size decode,
/// a rescale and a JPEG encode — about 400 ms of the node's CPU. A card on a
/// page has no business paying that on every refresh, and the picture changes
/// once a month.
/// </summary>
public sealed class WallpaperCacheHelper
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    private sealed record Entry(string DataUri, DateTime At);

    /// <summary>同一个位置缓存一份**原始字节**：`<img>` 那条路要的是字节，不是 data URI。</summary>
    private sealed record ImageEntry(byte[] Bytes, string Mime, DateTime At);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, ImageEntry> _images = new();

    /// <summary>关键串：一个节点上的不同 Target 各有各的壁纸。</summary>
    public static string Key(string nodeId, string targetId) => $"{nodeId}/{targetId}";

    /// <summary>The node's wallpaper as a data URL, or null when it is not cached or has expired.</summary>
    public string? Get(string key)
        => _entries.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.At < Ttl
            ? entry.DataUri
            : null;

    public void Set(string key, string dataUri)
        => _entries[key] = new Entry(dataUri, DateTime.UtcNow);

    /// <summary>卡片图的原始字节（`/api/hosts/image` 用），过期或没有就 null。</summary>
    public (byte[] Bytes, string Mime)? GetImage(string key)
        => _images.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.At < Ttl
            ? (entry.Bytes, entry.Mime)
            : null;

    public void SetImage(string key, byte[] bytes, string mime)
        => _images[key] = new ImageEntry(bytes, mime, DateTime.UtcNow);

    /// <summary>Drops what is held for this node — its address or token changed.</summary>
    public void Forget(string nodeId)
    {
        foreach (var key in _entries.Keys)
            if (key.StartsWith(nodeId + "/", StringComparison.Ordinal)) _entries.TryRemove(key, out _);

        foreach (var key in _images.Keys)
            if (key.StartsWith(nodeId + "/", StringComparison.Ordinal)) _images.TryRemove(key, out _);
    }
}
