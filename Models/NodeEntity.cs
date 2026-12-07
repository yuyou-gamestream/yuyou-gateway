using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>
/// 一台节点。**<see cref="SimApiBaseModel.Id"/> 就是它的身份**。
///
/// 只存"节点报上来的事实"：主机名、平台、版本、最后出现时间。
/// 不存在的两样东西，各有去处：
///   * **在线状态**：请求时现查注册表（`registry.Get(id) is not null`）。存库就会
///     和真实连接漂移——库说在线、连接早断了。
///   * **资源清单和名字**：在 <see cref="TargetEntity"/> 里。Node 只报 `{id,state,info}`，
///     名字归网关。
/// </summary>
public class NodeEntity : SimApiBaseModel
{
    /// <summary>节点自己报的主机名。第一次 hello 填上。</summary>
    public string Hostname { get; set; } = "";

    /// <summary>节点自己报的平台。</summary>
    public string Os { get; set; } = "";

    /// <summary>这条 WS 连接的对端地址（网关看到的那一侧），不是节点自报的。</summary>
    public string Ip { get; set; } = "";

    /// <summary>节点自己报的版本号。</summary>
    public string Version { get; set; } = "";

    /// <summary>最后一次收到 hello 的时间。离线时靠它显示"上次在线"。</summary>
    public DateTime LastSeenAt { get; set; } = DateTime.MinValue;
}

