using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>One share activation: a link token plus a PIN, bound to one device.</summary>
public class ShareLinkEntity : SimApiBaseModel
{
    public string SessionId { get; set; } = "";

    /// <summary>SHA-256 of the link token.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>SHA-256 of the 6-digit PIN.</summary>
    public string PinHash { get; set; } = "";

    public ViewerRole Role { get; set; } = ViewerRole.Viewer;
    public DateTime ExpiresAt { get; set; }

    /// <summary>SHA-256 of the one device bound to this activation; empty until bound.</summary>
    public string BoundCookieHash { get; set; } = "";

    public int PinFailures { get; set; }
    public bool Revoked { get; set; }
}
