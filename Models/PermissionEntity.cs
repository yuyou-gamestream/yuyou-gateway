using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>What one user may do on one Target. Target, not Node: a node can offer
/// several things (its own desktop, a plugin's PS5) and a user may be allowed to
/// watch one of them without touching the other.</summary>
public class PermissionEntity : SimApiBaseModel
{
    public string UserId { get; set; } = "";
    public string NodeId { get; set; } = "";

    /// <summary>
    /// 授权的那个资源。
    ///
    /// 空串是迁移前留下的节点级授权：它覆盖该节点的所有资源（包括以后新加的），
    /// 代码里按通配处理。新建的授权一定带 TargetId —— 授权界面上没有"整个节点"
    /// 这个选项。
    /// </summary>
    public string TargetId { get; set; } = "";

    /// <summary>Highest role this user may take on this Target.</summary>
    public ViewerRole MaxRole { get; set; } = ViewerRole.Full;

    public bool MayShare { get; set; }
}
