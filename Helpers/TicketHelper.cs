using System.Collections.Concurrent;
using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// What a redeemed ticket says: who the viewer is, and which of the node's
/// PeerConnections it belongs to. The viewer is minted BEFORE the socket exists
/// so the node can be told to build its side, and the id still matches when the
/// browser finally connects.
/// </summary>
public sealed record TicketGrant(string UserId, string SessionId, ViewerRole Role, string ViewerId);

/// <summary>
/// Short-lived WebSocket tickets. The REST call that starts or joins a session is
/// the authenticated one; the socket carries only a ticket, so a URL that leaks
/// (logs, history, a screenshot of DevTools) is worthless within a minute.
/// </summary>
public sealed class TicketHelper(PasswordHelper passwords)
{
    private readonly ConcurrentDictionary<string, (TicketGrant Grant, DateTime ExpiresAt)> _tickets = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public string Issue(TicketGrant grant)
    {
        var ticket = passwords.RandomToken(24);
        _tickets[ticket] = (grant, DateTime.UtcNow + Ttl);
        return ticket;
    }

    /// <summary>Single use: redeeming removes the ticket.</summary>
    public TicketGrant? Redeem(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        if (!_tickets.TryRemove(ticket, out var entry)) return null;
        if (entry.ExpiresAt < DateTime.UtcNow) return null;
        return entry.Grant;
    }

    /// <summary>Drops entries nobody will redeem, so a long-lived gateway does not grow.</summary>
    public void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, entry) in _tickets)
            if (entry.ExpiresAt < now) _tickets.TryRemove(key, out _);
    }
}
