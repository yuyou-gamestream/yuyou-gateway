using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>One client socket, identified by the viewerId the gateway minted.</summary>
public sealed class ViewerSocketHelper(WebSocket socket, Viewer viewer)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public Viewer Viewer { get; } = viewer;
    public WebSocket Socket { get; } = socket;
    public bool IsOpen => Socket.State == WebSocketState.Open;

    public async Task SendAsync(string type, object? data, CancellationToken ct = default)
    {
        if (!IsOpen) return;
        var bytes = Encoding.UTF8.GetBytes((data ?? new { }).ToWire(type));

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsOpen) return;
            await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task CloseAsync(string reason)
    {
        try
        {
            if (Socket.State == WebSocketState.Open)
                await Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
        }
        catch
        {
            // The peer is gone; nothing to report.
        }
    }
}

/// <summary>Every live viewer socket, by viewerId.</summary>
public sealed class ViewerRegistryHelper
{
    private readonly ConcurrentDictionary<string, ViewerSocketHelper> _viewers = new();

    public void Add(ViewerSocketHelper socket) => _viewers[socket.Viewer.ViewerId] = socket;

    public void Remove(string viewerId) => _viewers.TryRemove(viewerId, out _);

    public ViewerSocketHelper? Get(string viewerId)
        => _viewers.TryGetValue(viewerId, out var v) && v.IsOpen ? v : null;

    public ViewerSocketHelper[] ForSession(string sessionId)
        => _viewers.Values.Where(v => v.Viewer.SessionId == sessionId).ToArray();
}
