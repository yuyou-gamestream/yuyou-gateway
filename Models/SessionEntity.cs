using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>
/// 一条会话的落库记录。
///
/// 内存里的 <see cref="Session"/> 一重启就没了，而 Node 那边还在串。只有这张表
/// 记得"重启前我在串什么"，welcome 里的 resume 才有东西可说 —— 否则 Gateway 只能
/// 把每一路都停掉。（HA 前提，协议文档 §10.4。）
/// </summary>
public class SessionEntity : SimApiBaseModel
{
    /// <summary>Gateway 生成的会话 id，全局唯一。</summary>
    public string SessionId { get; set; } = "";

    public string NodeId { get; set; } = "";

    /// <summary>这张会话占的是哪张 Target。</summary>
    public string TargetId { get; set; } = "";

    public string OwnerUserId { get; set; } = "";

    /// <summary>created / signaling / connected / streaming / stopped / failed / stale。</summary>
    public string State { get; set; } = "created";

    /// <summary>Node 协商出来的实际值（不是请求值）。</summary>
    public string Codec { get; set; } = "";
    public string Encoder { get; set; } = "";
    public string Route { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }

    /// <summary>分享链接把会话顶到什么时候。零 = 按正常规则回收。</summary>
    public DateTime KeepAliveUntil { get; set; }
}
