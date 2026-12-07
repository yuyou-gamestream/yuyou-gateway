using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>
/// 一台节点上的一个资源（本机桌面、某台 PS5……）。
///
/// **资源清单归网关库，不归 Node**：Node 只知道"我现在有什么、它什么状态"，
/// 名字由网关保存（Node 既不存也不报，见 hello 里 target 的形状：`{id,state,info}`）。
/// 这样节点离线时主机页照样能列出资源，只是标成离线。
///
/// <see cref="SimApiBaseModel.Id"/> 就是资源 id，也是节点上那份配置文件的名字
/// （`targets/{id}.json`）：多实例是 md5(guid)，单实例是插件名。
/// </summary>
public class TargetEntity : SimApiBaseModel
{
    /// <summary>节点上的 target id（文件名对应的那个）。下发 Node 时用它，绝不用 Id。</summary>
    public string Target { get; set; } = "";

    /// <summary>它属于哪个节点（<see cref="NodeEntity.Id"/>）。</summary>
    public string NodeId { get; set; } = "";

    /// <summary>网关保存的显示名。空表示还没命名，界面回落到 id。</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// 节点最后一次给的那几行展示信息，`[{name,value}]` 的 JSON 原文。
    /// 纯展示，网关不解析内容。
    /// </summary>
    public string Info { get; set; } = "";
}

