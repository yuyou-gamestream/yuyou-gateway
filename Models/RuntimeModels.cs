namespace YuYou.Gateway.Models;

// ── What a node reports about itself ──────────────────────────────────────────

/// <summary>A display as the node saw it.</summary>
/// <param name="Primary">The OS's primary display.</param>
/// <param name="Attached">False for a display the node reports but has switched
/// off — listed on the page, never streamable.</param>
public sealed record DisplayItem(int Id, string Label, string Detail, int Width, int Height,
                                 int RefreshMilliHz, int GpuId, bool HdrActive,
                                 bool Primary = false, bool Attached = true);

public sealed record GpuItem(int Id, string Name, uint VendorId, string Driver,
                             string[] Encoders, string[] Codecs);

/// <summary>
/// 一条连接的能力快照，取自它最后一次 hello：机器层面（GPU、屏幕、编码器）再加上
/// 它下挂的 Target 列表。Target 那部分是"这条连接能开哪几路会话"的唯一答案。
/// </summary>
public sealed class NodeCaps
{
    public string CaptureApi { get; init; } = "";
    public GpuItem[] Gpus { get; init; } = [];
    public DisplayItem[] Displays { get; init; } = [];
    public bool VirtualDisplay { get; init; }
    public string[] HdrCodecs { get; init; } = [];

    public TargetDto[] Targets { get; init; } = [];
    public HelloCapabilities Capabilities { get; init; } = new();

    public static readonly NodeCaps Empty = new();

    /// <summary>把节点报的 hello 折成运行时能力快照。</summary>
    public static NodeCaps FromHello(HelloData hello) => new()
    {
        CaptureApi = hello.CaptureApi,
        Gpus = hello.Gpus.Select(g => new GpuItem(g.Id, g.Name, g.VendorId, g.Driver,
                                                  g.Encoders, g.Codecs)).ToArray(),
        Displays = hello.Displays.Select(d => new DisplayItem(d.Id, d.Label, d.Detail, d.Width,
                                                             d.Height, d.RefreshMilliHz, d.GpuId,
                                                             d.HdrActive, d.Primary, d.Attached)).ToArray(),
        VirtualDisplay = hello.VirtualDisplay?.Supported ?? false,
        HdrCodecs = hello.Gpus.SelectMany(g => g.Codecs).Distinct().ToArray(),
        Targets = hello.Targets,
        Capabilities = hello.Capabilities,
    };
}

// ── Live state (never persisted) ──────────────────────────────────────────────

/// <summary>One stream viewer: the gateway's handle on a node-side PeerConnection.</summary>
public sealed class Viewer
{
    public required string ViewerId { get; init; }
    public required string SessionId { get; init; }
    public required string NodeId { get; init; }
    public ViewerRole Role { get; init; }
    public string UserId { get; init; } = "";
    public DateTime JoinedAt { get; } = DateTime.UtcNow;

    /// <summary>
    /// 分享链接带进来的观众（`share:&lt;linkId&gt;`）。
    ///
    /// 这不是"一台设备"，而是一群看同一个链接的人：**多流只能从这儿来**。
    /// 所以新设备接管会话时，分享观众不被顶掉（见 SessionHelper.TakeOver）。
    /// </summary>
    public bool IsShare => UserId.StartsWith("share:", StringComparison.Ordinal);
}

/// <summary>One session: a (node, target) pair, one encoder, N viewers.</summary>
public sealed class Session
{
    public required string SessionId { get; init; }
    public required string NodeId { get; init; }
    public string TargetId { get; init; } = "";
    public string OwnerUserId { get; init; } = "";
    public SessionState State { get; set; } = SessionState.Created;

    /// <summary>Negotiated by the node and reported back on session.created.</summary>
    public string Codec { get; set; } = "";
    public string Encoder { get; set; } = "";
    public string Route { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }

    /// <summary>
    /// 发起时**要的**是什么样的。
    ///
    /// 判断"这次请求和现有的会话是不是同一件事"必须用这一组，不能用协商结果：
    /// 请求 720p 而引擎按原生 1440p 编码是很常见的（它不改变显示器模式），
    /// 拿协商值去比会让每一个请求都看起来"参数变了"，于是每次都重建会话。
    /// </summary>
    public string RequestedCodec { get; init; } = "";
    public int RequestedWidth { get; init; }
    public int RequestedHeight { get; init; }
    public int RequestedFps { get; init; }

    /// <summary>
    /// While this is in the future the session outlives its viewers: closing the
    /// stream page must not end something a share link is about to open. Zero
    /// means the usual rule — the last viewer out starts the reaper.
    /// </summary>
    public DateTime KeepAliveUntil { get; set; }
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    /// <summary>
    /// 引擎真的起来了（收到 `session.created`）才完成。`sessions/start` 等它 ——
    /// ack 只代表"收到了"，那时候节点还在起编码器，前端却不能等：它一拿到响应
    /// 就去连 viewer socket 了。
    ///
    /// 失败（`session.ended` / `ack{ok:false}`）时给 false。
    /// </summary>
    public TaskCompletionSource<bool> Ready { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 节点说的失败原因（`session.ended.err`），拿给发起人看。
    ///
    /// 这一路以前是断的：节点在事件里写清了"插件退出了，原因是编码器不支持这个
    /// codec"，网关只把它记进日志，然后回了前端一句"节点没能把这场会话跑起来"。
    /// 界面上一律是"启动失败"，人只能去翻 node.log。
    /// </summary>
    public string FailureReason { get; set; } = "";
}


