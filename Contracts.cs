using System.Text.Json;
using System.Text.Json.Serialization;

namespace YuYou.Gateway;

// ── Envelope ──────────────────────────────────────────────────────────────────
//
// Every message on both WebSockets is this envelope. Requests carry an id and
// must be answered with the same id; events carry none and are one-way.

public sealed class Envelope
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("t")] public string Type { get; set; } = "";
    /// <summary>Present on acknowledgements; null on events.</summary>
    [JsonPropertyName("ok")] public bool? Ok { get; set; }
    [JsonPropertyName("ts")] public long Ts { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    [JsonPropertyName("data")] public JsonElement Data { get; set; }
    /// <summary>The refusal a failed acknowledgement carries: <c>{code, msg}</c>.
    /// It sits beside <c>data</c>, not inside it — reading it from the wrong place
    /// turns every node-side reason into "节点拒绝了会话". Nullable on purpose: a
    /// default <c>JsonElement</c> is Undefined and throws when the envelope is
    /// serialised back out, which killed the viewer socket.</summary>
    [JsonPropertyName("err")] public JsonElement? Err { get; set; }
}

public static class EnvelopeExtensions
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static T? As<T>(this Envelope? envelope) where T : class
    {
        if (envelope is null || envelope.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;

        // 失败的信封里装的是 {ok:false,err:{...}}，反序列化成任何 DTO 都会得到一个
        // 空对象而不是 null —— 那会让"节点没应答"伪装成"节点答了，只是什么都没说"。
        if (envelope.Ok is false) return null;

        return envelope.Data.Deserialize<T>(Json);
    }

    public static string ToWire(this object? payload, string type, string? id = null)
        => JsonSerializer.Serialize(new Envelope
        {
            Id = id,
            Type = type,
            Data = JsonSerializer.SerializeToElement(payload, Json),
        }, Json);

    public static string Ok(this string? id, object? payload = null)
        => JsonSerializer.Serialize(new
        {
            v = 1,
            id,
            t = "ack",
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ok = true,
            data = payload,
        }, Json);

    public static string Err(this string? id, string code, string message)
        => JsonSerializer.Serialize(new
        {
            v = 1,
            id,
            t = "ack",
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ok = false,
            err = new { code, msg = message },
        }, Json);
}

// ── Error codes (§11.1) ───────────────────────────────────────────────────────
//
// 前缀就是归属：node.* 是连接与容量，target.* 是 Target 与设备，session.* 是会
// 话，protocol.* 是协议层。两侧都只认这些字符串，所以集中放在一处。

public static class NodeErrorCodes
{
    public const string TokenInvalid = "node.token_invalid";
    public const string NotApproved = "node.not_approved";
    public const string Draining = "node.draining";
    public const string Busy = "node.busy";
    public const string Timeout = "node.timeout";
    public const string Unreachable = "node.unreachable";

    public const string TargetNotFound = "target.not_found";
    public const string TargetBusy = "target.busy";
    public const string TargetOffline = "target.offline";
    public const string TargetWaking = "target.waking";
    public const string TargetPairingRequired = "target.pairing_required";
    public const string TargetPairingFailed = "target.pairing_failed";
    public const string TargetCodecUnsupported = "target.codec_unsupported";
    public const string TargetPowerUnsupported = "target.power_unsupported";
    public const string TargetPowerFailed = "target.power_failed";
    public const string TargetConfigUnsupported = "target.config_unsupported";
    public const string TargetKindUnsupported = "target.kind_unsupported";

    public const string SessionNotFound = "session.not_found";
    public const string SessionNoEncoder = "session.no_encoder";

    public const string ConfigInvalid = "config.invalid";

    public const string SnapshotFailed = "snapshot.failed";
    public const string SnapshotUnsupported = "snapshot.unsupported";
    public const string WallpaperNone = "wallpaper.none";

    public const string UnknownType = "protocol.unknown_type";
    public const string UnsupportedVersion = "protocol.unsupported_version";
    public const string TooLarge = "protocol.too_large";

    public const string TurnUnreachable = "turn.unreachable";
    public const string ResourceExhausted = "resource.exhausted";
    public const string IceMisconfigured = "ice.misconfigured";
}

// ── Node → gateway ────────────────────────────────────────────────────────────

/// <summary>
/// The node's whole identity and capability set, sent as an event when it connects
/// and again (in full) whenever a Target appears, disappears or changes. Never a
/// diff: a full snapshot is idempotent and leaves no ghost Target behind.
/// </summary>
public sealed class HelloData
{
    public string NodeVersion { get; set; } = "";
    public string Hostname { get; set; } = "";
    /// <summary>节点自己在 node.json 里起的名字。空表示"用 hostname 就行"。</summary>
    public string Name { get; set; } = "";
    public string Os { get; set; } = "";
    public string Arch { get; set; } = "";
    /// <summary>Changes every boot, which is what tells "机器重启了" from "网络抖了一下".</summary>
    public string BootId { get; set; } = "";
    public string Ip { get; set; } = "";

    public HelloCapabilities Capabilities { get; set; } = new();

    /// <summary>Every Target this node can stream, in full.</summary>
    public TargetDto[] Targets { get; set; } = [];

    /// <summary>这台机器装了哪些插件（`node.json` 的 plugins + `--describe` 的结果）。
    /// 只描述"能加什么"，不含实例——实例在 Targets 里。</summary>
    public PluginDto[] Plugins { get; set; } = [];

    // 下面三样是节点页用的本机细节。文档 §4.2 的 hello 里没有它们（屏幕挂在
    // targets[].displays 上），但"这台机器有哪些 GPU 和编码器"排障时还要看得见，
    // 所以照样上报，只是卡片不再认它们。
    public string CaptureApi { get; set; } = "";
    public GpuDto[] Gpus { get; set; } = [];
    public DisplayDto[] Displays { get; set; } = [];
    public VirtualDisplayDto? VirtualDisplay { get; set; }

    /// <summary>这台机器能用哪些编码器接口（nvenc / oneVPL / openh264…）。
    /// 节点详情里显示的就是它——比"有几块 GPU"更能回答"为什么串不动"。</summary>
    public string[] Encoders { get; set; } = [];
}

public sealed class HelloCapabilities
{
    /// <summary>Node 级 config.get/set。</summary>
    public bool Config { get; set; }
    /// <summary>target.add / target.remove。</summary>
    public bool TargetManage { get; set; }
    public bool Snapshot { get; set; }
    public bool Wallpaper { get; set; }
    /// <summary>支持 §7 的分片传输。</summary>
    public bool Blob { get; set; }
    public int MaxSessions { get; set; } = 1;
    public int MaxViewersPerSession { get; set; } = 8;
    /// <summary>单次分片传输的原始字节上限。</summary>
    public int MaxBlobBytes { get; set; } = 4 * 1024 * 1024;
}

public sealed class GpuDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public uint VendorId { get; set; }
    public string Driver { get; set; } = "";
    public string[] Encoders { get; set; } = [];
    public string[] Codecs { get; set; } = [];
}

public sealed class DisplayDto
{
    public int Id { get; set; }
    /// <summary>插件类型（ps5 / pc …）。Node 从文件名拆出来报的。</summary>
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int RefreshMilliHz { get; set; }
    public int GpuId { get; set; }
    public bool HdrActive { get; set; }
    /// <summary>The OS's primary display.</summary>
    public bool Primary { get; set; }
    /// <summary>False for a display the node knows about but has switched off: it
    /// can be listed, never streamed.</summary>
    public bool Attached { get; set; } = true;
}

public sealed class VirtualDisplayDto
{
    public bool Supported { get; set; }
    public string Kind { get; set; } = "";
}

public sealed class HeartbeatData
{
    /// <summary>节点自增，心跳回执带回来，用来对齐"我这条回执是给哪次心跳的"。</summary>
    public long Seq { get; set; }
    /// <summary>每个 Target 的一句话现况。Gateway 不猜 state，只抄。</summary>
    public TargetStateData[] Targets { get; set; } = [];
    public LoadDto? Load { get; set; }
}

/// <summary>一个 Target 的现况。心跳里是简版，target.probe 的应答里也是这个形状。</summary>
public sealed class TargetStateData
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string StateDetail { get; set; } = "";
    /// <summary>纯展示的几行信息：`[{name,value}]` 的原文。Node 生成，Gateway 不解析。</summary>
    public System.Text.Json.JsonElement? Info { get; set; }
    /// <summary>state=busy 时占用它的 Session。</summary>
    public string SessionId { get; set; } = "";
}

public sealed class LoadDto
{
    public int Cpu { get; set; }
    public int Gpu { get; set; }
    public int Sessions { get; set; }
    public int KbpsIn { get; set; }
    public int KbpsOut { get; set; }
}

public sealed class SessionCreatedData
{
    public string SessionId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public NegotiatedDto Negotiated { get; set; } = new();
}

public sealed class NegotiatedDto
{
    public string Codec { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public bool Hdr { get; set; }
    /// <summary>encode（本机编码）或 passthrough（转发源代码流）。</summary>
    public string Mode { get; set; } = "";
    public string Route { get; set; } = "";
    /// <summary>从 session.create 到出第一帧花了多久，直通与编码差别很大。</summary>
    public int StartupMs { get; set; }
    /// <summary>passthrough 时这里是源的名字（REMOTE_PLAY / MOONLIGHT），不是本地编码器。</summary>
    public string Encoder { get; set; } = "";
    /// <summary>浏览器建解码器要的东西。缺了它，Viewer 只能猜 profile/level。</summary>
    public DecoderConfigDto? DecoderConfig { get; set; }
}

public sealed class DecoderConfigDto
{
    /// <summary>从码流的 SPS 里读出来的 codec 字符串，例如 avc1.640028。</summary>
    public string Codec { get; set; } = "";
    /// <summary>base64 的 SPS+PPS，null 表示不需要/没有。</summary>
    public string? Description { get; set; }
}

public sealed class SessionStatsData
{
    public string SessionId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public int Fps { get; set; }
    public int BitrateActual { get; set; }
    public int Dropped { get; set; }
    public string Encoder { get; set; } = "";
    public int Viewers { get; set; }
    /// <summary>上游那一段（Node ↔ PS5/Xbox）的统计。不单独统计的话，卡顿永远被归到 Gateway 头上。</summary>
    public UpstreamStatsDto? Upstream { get; set; }
    public IceStatsDto? Ice { get; set; }
}

public sealed class UpstreamStatsDto
{
    public int RttMs { get; set; }
    public double LossPct { get; set; }
}

public sealed class IceStatsDto
{
    /// <summary>选中的 TURN 实例名，纯 P2P 时为空。</summary>
    public string Turn { get; set; } = "";
    public int RttMs { get; set; }
    /// <summary>例如 relay/relay、host/host。</summary>
    public string PairType { get; set; } = "";
}

public sealed class SessionEndedData
{
    public string SessionId { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>失败时的结构化错误。正常结束（no_viewers / stopped_by_gateway）没有这个字段。</summary>
    public SessionEndedErrorData? Err { get; set; }
}

public sealed class SessionEndedErrorData
{
    public string Code { get; set; } = "";
    public string Msg { get; set; } = "";
}

public sealed class SignalIceData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    /// <summary>哪一条 PeerConnection："media"（音视频）或 "control"（键鼠/手柄）。</summary>
    public string Channel { get; set; } = "media";
    public string? Candidate { get; set; }
    public string? Mid { get; set; }
}

public sealed class SdpData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    public string Channel { get; set; } = "media";
    public string Sdp { get; set; } = "";
}

public sealed class ViewerClosedData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    /// <summary>Node 侧踢人的原因，例如 pc_failed。</summary>
    public string Reason { get; set; } = "";
}

/// <summary>
/// Gateway → 观众：另一台设备接手了这路会话，这一台该退出了。
///
/// 一个会话同时只服务一台设备（要多人看走分享链接），所以新设备一来，旧的那台
/// 收到这条就收工，前端回到主机页并说明原因。
/// </summary>
public sealed class ViewerTakenOverData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
}

// ── Gateway → node ────────────────────────────────────────────────────────────

public sealed class WelcomeData
{
    public string NodeId { get; set; } = "";
    public bool Approved { get; set; }
    public int HeartbeatSec { get; set; } = 5;
    public string GatewayVersion { get; set; } = "";
    public WelcomeLimits Limits { get; set; } = new();

    /// <summary>给"Gateway 自己重启过"用：表空了，但 hello 说 Node 还在串某几路。</summary>
    public ResumeDto? Resume { get; set; }
}

public sealed class WelcomeLimits
{
    public int MaxSessions { get; set; } = 2;
    public int MaxViewersPerSession { get; set; } = 8;
    public int MaxInFlight { get; set; } = 8;
    public int MaxMessageBytes { get; set; } = 256 * 1024;
}

public sealed class ResumeDto
{
    public ResumeSessionDto[] Sessions { get; set; } = [];
}

public sealed class ResumeSessionDto
{
    public string SessionId { get; set; } = "";
    public string TargetId { get; set; } = "";
    /// <summary>keep（继续串，等 viewer.join）或 stop（停掉并报 orphaned）。</summary>
    public string Action { get; set; } = "keep";
}

public sealed class HeartbeatAckData
{
    public long ServerTime { get; set; }
    public long Seq { get; set; }
}

public sealed class SessionCreateData
{
    public string SessionId { get; set; } = "";
    /// <summary>必填：会话开在哪张 Target 上。一条连接可以同时跑多路。</summary>
    public string TargetId { get; set; } = "";
    public ProfileDto Profile { get; set; } = new();

    /// <summary>ICE 服务器与策略。和浏览器 RTCConfiguration.iceServers 同构。</summary>
    public IceDto Ice { get; set; } = new();

    public string SessionToken { get; set; } = "";

    /// <summary>Commands for this session only. Whether they replace or join the
    /// node's own is the node's decision (its `*Always` flags).</summary>
    public SessionCommands? Commands { get; set; }

    /// <summary>What to do when the chosen display is not on the desktop: leave it
    /// alone ("off"), attach it beside the existing ones ("extend"), or make it the
    /// only one ("only"). A display already on the desktop ignores this.</summary>
    public string VirtualDisplay { get; set; } = "off";
}

/// <summary>发起方这次会话专用的启停命令。</summary>
public class SessionCommands
{
    public string Start { get; set; } = "";
    public string Stop { get; set; } = "";
}

public sealed class ProfileDto
{
    public string Codec { get; set; } = "hevc";
    public int Fps { get; set; }
    public int MaxBitrateKbps { get; set; } = 20000;
    public bool Hdr { get; set; }
    public bool Yuv444 { get; set; }
    public int FeedHeight { get; set; } = 1080;
    public bool CompositeCursor { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>一组 ICE 服务器加一条策略，原样下发给 Node 和 Viewer。</summary>
public sealed class IceDto
{
    public IceServerDto[] Servers { get; set; } = [];
    /// <summary>all（先试直连）或 relay（媒体必须过中继）。</summary>
    public string Policy { get; set; } = "all";
}

public sealed class IceServerDto
{
    /// <summary>同一个实例的 turn:/turns:/?transport=tcp 写一条，客户端自己挑。</summary>
    public string[] Urls { get; set; } = [];
    /// <summary>STUN 项没有这两个字段；TURN 项必须有。</summary>
    public string? Username { get; set; }
    public string? Credential { get; set; }
}

/// <summary>
/// Viewer 侧沿用的旧形状（浏览器那条契约这次不动）。TURN 改成一列服务器之后，
/// 这里只是"列表里第一个 TURN 项"的投影，新代码一律用 <see cref="IceDto"/>。
/// </summary>
public sealed class TurnDto
{
    public string Url { get; set; } = "";

    /// <summary>
    /// The same server, asked a different question: where does the other end see
    /// me? It is what lets two peers behind NAT meet without the relay.
    /// </summary>
    public string Stun { get; set; } = "";

    public string User { get; set; } = "";
    public string Pass { get; set; } = "";
}

public sealed class SessionTuneData
{
    public string SessionId { get; set; } = "";
    public int? BitrateKbps { get; set; }
    public int? FpsCap { get; set; }
    public bool? CompositeCursor { get; set; }
}

public sealed class SessionRefRequest
{
    public string SessionId { get; set; } = "";
}

/// <summary>Gateway → node: leave this session alone until <see cref="Until"/>
/// (unix seconds, 0 = drop the hold). A share link is out, so the node's own
/// "nobody watched for 30 s" reaper must not stop encoding for it.</summary>
public sealed class SessionKeepAliveRequest
{
    public string SessionId { get; set; } = "";
    public long Until { get; set; }
}

/// <summary>Gateway → node: a viewer appeared and wants a PeerConnection.</summary>
public sealed class ViewerJoinData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    public string Role { get; set; } = "viewer";

    /// <summary>Where the node should reach the browser: its reserved relayed
    /// address. Given up front so no candidate has to be exchanged.
    ///
    /// 空字符串是正常情况，不是缺字段：没有中继可预知时（只配了 STUN），Node
    /// 该走标准 ICE，自己收 host/srflx 再交换 candidate。</summary>
    public string PeerAddress { get; set; } = "";
    public ushort PeerPort { get; set; }

    /// <summary>True asks the node to rebuild this viewer's connection relay-only.
    /// The policy cannot be changed on a live connection, so this is a restart.</summary>
    public bool Relay { get; set; }

    /// <summary>可选：只为这个 Viewer 覆盖 TURN 实例。不填 = 用 session.create 的默认。</summary>
    public IceDto? Ice { get; set; }
}

public sealed class SignalToNodeData
{
    public string SessionId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    /// <summary>哪一条 PeerConnection："media"（音视频）或 "control"（键鼠/手柄）。</summary>
    public string Channel { get; set; } = "media";
    public string? Sdp { get; set; }
    public string? Candidate { get; set; }
    public string? Mid { get; set; }
}

// ── Target (§5.1) ─────────────────────────────────────────────────────────────

/// <summary>
/// One entry the node can stream: a PS5, an Xbox, a Sunshine box, the local
/// desktop. Fields follow the protocol document exactly — the card in the UI and
/// the fields on the wire are the same list.
/// </summary>
public sealed class TargetDto
{
    /// <summary>Node 内唯一且稳定：[a-z0-9][a-z0-9._-]{0,31}。</summary>
    public string Id { get; set; } = "";
    /// <summary>local | virtual | upstream。</summary>
    public string Kind { get; set; } = "";
    /// <summary>自由字符串，只用于展示（ps5 / xbox / moon-rig）。</summary>
    public string Device { get; set; } = "";
    /// <summary>插件类型（ps5 / pc …）。Node 从文件名拆出来报的。</summary>
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>idle | busy | offline | waking | linking | error。Node 的判断，Gateway 不猜。</summary>
    public string State { get; set; } = "";
    public string StateDetail { get; set; } = "";
    /// <summary>纯展示的几行信息：`[{name,value}]` 的原文。Node 生成，Gateway 不解析。</summary>
    public System.Text.Json.JsonElement? Info { get; set; }
    /// <summary>state=busy 时占用它的 Session。</summary>
    public string SessionId { get; set; } = "";

    /// <summary>同一时刻只允许一个 Session。PS5/Xbox 的协议限制，不是策略。</summary>
    public bool Exclusive { get; set; }
    /// <summary>能不能截图。upstream 恒 false。</summary>
    public bool Thumbnail { get; set; }
    /// <summary>能不能 target.config.*。local/virtual 恒 false。</summary>
    public bool Configurable { get; set; }
    /// <summary>能不能 target.link。只有 upstream。</summary>
    public bool Linkable { get; set; }
    /// <summary>可用电源动作（wake / standby），空数组 = 不支持。</summary>
    public string[] Power { get; set; } = [];

    public TargetVideoDto Video { get; set; } = new();
    public TargetAudioDto Audio { get; set; } = new();
    public TargetInputDto Input { get; set; } = new();
    /// <summary>只有 local/virtual 有内容，其它必须是空数组。</summary>
    public TargetDisplayDto[] Displays { get; set; } = [];
}

public sealed class TargetVideoDto
{
    /// <summary>encode（本机编码）或 passthrough（转发源代码流）。</summary>
    public string Mode { get; set; } = "";
    /// <summary>源实际能给出的 codec，不是我们希望的。</summary>
    public string[] Codecs { get; set; } = [];
    public int MaxWidth { get; set; }
    public int MaxHeight { get; set; }
    public int MaxFps { get; set; }
    public bool Hdr { get; set; }
}

public sealed class TargetAudioDto
{
    public string[] Codecs { get; set; } = [];
    public int Channels { get; set; }
}

public sealed class TargetInputDto
{
    public bool Keyboard { get; set; }
    public bool Mouse { get; set; }
    public bool Pad { get; set; }
}

public sealed class TargetDisplayDto
{
    public int Id { get; set; }
    /// <summary>插件类型（ps5 / pc …）。Node 从文件名拆出来报的。</summary>
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Refresh rate in milli-Hz (120000 = 120 Hz), as the Node measures it.</summary>
    public int RefreshMilliHz { get; set; }
    public int GpuId { get; set; }
    public bool HdrActive { get; set; }
    public bool Primary { get; set; }
    /// <summary>False for a display the node has switched off: listed, not streamable.</summary>
    public bool Attached { get; set; } = true;
}

// ── target.* (§5.3 – §5.6) ────────────────────────────────────────────────────

public sealed class TargetAddData
{
    /// <summary>插件类型：`node.json` 的 plugins 里那些名字之一（pc / ps5 / …）。</summary>
    public string Type { get; set; } = "";
    /// <summary>用户填的短 id。多实例插件必填，Node 把它拼成 `{type}-{id}`
    /// （ps5 + 1 → ps5-1）；单实例插件忽略它，身份就是类型名。</summary>
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>实例配置：插件 `--describe` 里那些字段，按 id 填值。</summary>
    public JsonElement? Data { get; set; }
}

public sealed class TargetAddResult
{
    public string TargetId { get; set; } = "";
    public string State { get; set; } = "";
}

public sealed class TargetRemoveData
{
    public string TargetId { get; set; } = "";
    /// <summary>有活动 Session 时：false → target.busy；true → 先销毁会话再删。</summary>
    public bool Force { get; set; }
}

public sealed class TargetProbeData
{
    public string[] TargetIds { get; set; } = [];
}

public sealed class TargetProbeResult
{
    public TargetStateData[] Targets { get; set; } = [];
}

public sealed class TargetLinkData
{
    public string TargetId { get; set; } = "";
    /// <summary>begin | submit | cancel | forget。</summary>
    public string Action { get; set; } = "begin";
    public string? Pin { get; set; }
}

public sealed class TargetLinkResult
{
    /// <summary>pin | oauth。</summary>
    public string Method { get; set; } = "";
    /// <summary>awaiting-user | authorized | failed。</summary>
    public string Phase { get; set; } = "";
    public string? PinHint { get; set; }
    public string? Url { get; set; }
    public string? UserCode { get; set; }
    public int ExpiresInSec { get; set; }
}

public sealed class TargetPowerData
{
    public string TargetId { get; set; } = "";
    /// <summary>必须在 target.power 里，否则 target.power_unsupported。</summary>
    public string Action { get; set; } = "";
}

public sealed class TargetPowerResult
{
    public string State { get; set; } = "";
}

public sealed class TargetConfigGetData
{
    public string TargetId { get; set; } = "";
}

public sealed class TargetConfigSetData
{
    public string TargetId { get; set; } = "";
    public JsonElement? Data { get; set; }
}

/// <summary>target.config.get 的应答：字段由 Node 定义，Gateway 原样转发。</summary>
public sealed class TargetConfigFields
{
    public TargetConfigField[] Fields { get; set; } = [];
}

public sealed class TargetConfigField
{
    public string Id { get; set; } = "";
    /// <summary>string | secret | int | bool | enum。</summary>
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>secret 字段永远回空串，用 <see cref="Set"/> 说明有没有值。</summary>
    public JsonElement? Value { get; set; }
    public bool? Set { get; set; }
    public TargetConfigOption[]? Options { get; set; }
    /// <summary>改了要重建 Session 才生效。</summary>
    public bool Restart { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
}

public sealed class TargetConfigOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class TargetConfigSetResult
{
    public bool Saved { get; set; }
    public string[] Applied { get; set; } = [];
    public bool Restart { get; set; }
}

// ── Blob (§7) ─────────────────────────────────────────────────────────────────

/// <summary>ack 里先说清有多大，再开始传分片。</summary>
public sealed class BlobDescriptor
{
    public long Bytes { get; set; }
    public int Chunks { get; set; }
    public int ChunkBytes { get; set; }
    public string Mime { get; set; } = "";
}

/// <summary>带 blob 的请求，其 ack 的 data 就是这个形状。</summary>
public sealed class BlobAckData
{
    public BlobDescriptor? Blob { get; set; }
}

public sealed class BlobChunkData
{
    /// <summary>发起这次传输的请求 id。</summary>
    public string Id { get; set; } = "";
    public int Index { get; set; }
    /// <summary>base64。用文本帧而不是二进制帧，读循环只有一条路径。</summary>
    public string Data { get; set; } = "";
}

public sealed class BlobEndData
{
    public string Id { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class BlobAbortData
{
    public string Id { get; set; } = "";
    public string Code { get; set; } = "";
    public string Msg { get; set; } = "";
}

// ── Client ↔ gateway ──────────────────────────────────────────────────────────

public sealed class JoinData
{
    public string SessionId { get; set; } = "";
    /// <summary>Empty for the owner; the share token for a guest.</summary>
    public string? ShareToken { get; set; }
    public string? Pin { get; set; }
}

public sealed class AssignedData
{
    public string SessionId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    public string Role { get; set; } = "viewer";
    public TurnDto Turn { get; set; } = new();
    public IceDto Ice { get; set; } = new();

    /// <summary>Where the browser should reach the node: its reserved relayed
    /// address, known before either side allocates. Empty when there is no relay
    /// to predict — the browser then runs standard ICE.</summary>
    public string PeerAddress { get; set; } = "";
    public ushort PeerPort { get; set; }
}

public sealed class ClientSdpData
{
    /// <summary>"media" 或 "control"；老前端不发，按 media 算。</summary>
    public string Channel { get; set; } = "media";
    public string Sdp { get; set; } = "";
}

public sealed class ClientIceData
{
    public string Channel { get; set; } = "media";
    public string? Candidate { get; set; }
    public string? Mid { get; set; }
}

/// <summary>The viewer asking for a relayed-only path, or back to direct.</summary>
public sealed class ClientPathData
{
    public bool Relay { get; set; }
}

/// <summary>One Target that is streaming right now.</summary>
public sealed class ActiveSessionItem
{
    public string SessionId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime StartedAt { get; set; }
}

/// <summary>End whatever a machine is streaming, named by the node itself.</summary>
public class NodeStopRequest
{
    /// <summary>网关自己的资源 Id（卡片上那个），不是节点侧的 target id。</summary>
    public string Id { get; set; } = "";
}
// ── REST DTOs ─────────────────────────────────────────────────────────────────

public class LoginRequest
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

/// <summary>Only the token: the caller's role travels with it, and nothing else
/// about an account belongs in a login response.</summary>
public class LoginResponse
{
    public string Token { get; set; } = "";
}

public class NodeUpdateRequest
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
}

/// <summary>Just an id, nothing required: a missing one is a 404 here, not a
/// model-validation complaint about a field.</summary>
public class NodeIdRequest
{
    public string? Id { get; set; }
}

public class NodeConfigRequest
{
    public string? Id { get; set; }
    /// <summary>Field id → new value, as the node's own schema names them.</summary>
    public System.Text.Json.JsonElement? Values { get; set; }
}

/// <summary>What `config.get` answers with.</summary>
public class ConfigEnvelope
{
    public System.Text.Json.JsonElement? Config { get; set; }
}

/// <summary>The bare shape of an acknowledgement, when only ok/err matters.</summary>
public class AckEnvelope
{
    public bool Ok { get; set; }
}

/// <summary>节点列表里的资源：只有 Node 真正会说的四样，别的一概不发。</summary>
public sealed class TargetBrief
{
    public string Id { get; set; } = "";
    /// <summary>插件类型（ps5 / pc …）。Node 从文件名拆出来报的。</summary>
    public string Type { get; set; } = "";
    /// <summary>网关库里的显示名；空则界面回落到 id。</summary>
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    /// <summary>纯展示的几行，`[{name,value}]` 原文。</summary>
    public System.Text.Json.JsonElement? Info { get; set; }
}

public class NodeItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string Os { get; set; } = "";
    public string NodeVersion { get; set; } = "";
    public string State { get; set; } = "";
    public bool Approved { get; set; }
    public DateTime LastSeenAt { get; set; }
    public bool Online { get; set; }
    public TargetBrief[] Targets { get; set; } = [];
    public DisplayItem[] Displays { get; set; } = [];
    public GpuItem[] Gpus { get; set; } = [];
    public string[] Encoders { get; set; } = [];

    /// <summary>这台机器装了哪些插件，以及每个能配什么。节点页的「添加」用它出菜单。</summary>
    public PluginDto[] Plugins { get; set; } = [];
}

/// <summary>一类插件，以及它能配什么。实例是 Target，这个是"菜单"。</summary>
public sealed class PluginDto
{
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>能不能加多个（PS5 可以，本机桌面只有一块）。</summary>
    public bool MultiInstance { get; set; }
    /// <summary>`--describe` 答上来了没有。false 表示 exe 不在或坏了。</summary>
    public bool Available { get; set; }
    /// <summary>添加实例时要填的字段，插件自己声明，网关只渲染。</summary>
    public JsonElement? Fields { get; set; }
}

/// <summary>One card on the hosts page: what a Target is, not what a display is.
/// The pair (nodeId, targetId) is the identity — the same node can offer several.</summary>
public class HostItem
{
    /// <summary>资源 id（不带类型前缀，和 Node 报的一致）。</summary>
    public string Id { get; set; } = "";

    /// <summary>idle | busy | offline。节点离线时这里是 offline。</summary>
    public string State { get; set; } = "";

    /// <summary>网关库里保存的显示名；空则界面回落到 id。</summary>
    public string Name { get; set; } = "";

    /// <summary>这个用户在这张卡上的权限（Full / Viewer）。</summary>
    public ViewerRole Permission { get; set; }

    /// <summary>卡片图的地址（可空）：GET /api/hosts/wallpaper?target=&lt;id&gt;</summary>
    public string Image { get; set; } = "";

    /// <summary>节点给的"现在为什么不能串"那句话（离线、唤醒中、未绑定…），鼠标悬停时显示。</summary>
    public string StateDetail { get; set; } = "";

    /// <summary>state=busy 时占用它的会话。卡片靠它给出「结束串流」和「接管」——
    /// 这两个动作都是对会话做的，光有资源 id 找不到正在跑的那一路。</summary>
    public string SessionId { get; set; } = "";

    /// <summary>encode（本机编码，可以指定分辨率帧率）或 passthrough（转发上游码流，
    /// 画面参数由上游决定，送了也会被忽略）。</summary>
    public string VideoMode { get; set; } = "";
}

public class HostProbeRequest
{
    /// <summary>Nodes to ask; empty means every visible one.</summary>
    public string[]? NodeIds { get; set; }
}

/// <summary>One node's answer to a probe, as the hosts page needs it.</summary>
public class HostProbeItem
{
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string NodeIp { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string NodeVersion { get; set; } = "";
    public string State { get; set; } = "offline";
    /// <summary>每个 Target 现场问到的状态。</summary>
    public TargetStateData[] Targets { get; set; } = [];
    public ViewerRole MaxRole { get; set; }
}

public class WallpaperRequest
{
    public string? NodeId { get; set; }
    /// <summary>哪张 Target 的壁纸。留空表示这台机器只有一张卡片。</summary>
    public string? TargetId { get; set; }
    /// <summary>Ignore the cache and ask the node again — the refresh button.</summary>
    public bool Force { get; set; }
}

public class WallpaperItem
{
    public string NodeId { get; set; } = "";
    public string TargetId { get; set; } = "";
    /// <summary>A data URL. Empty when the node did not answer.</summary>
    public string DataUri { get; set; } = "";
}

/// <summary>一张截图，作为 data URL 返回。字节走 WS 分片，这里只是一个投影。</summary>
public class SnapshotItem
{
    public string NodeId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string Mime { get; set; } = "";
    public string DataUri { get; set; } = "";
}

public class NodeSnapshotRequest
{
    public string Id { get; set; } = "";
    public string? TargetId { get; set; }
    /// <summary>0 means the node's own default (it is told to stay ≤ 960 wide).</summary>
    public int MaxWidth { get; set; }
}

public class StartSessionRequest
{
    public string NodeId { get; set; } = "";

    /// <summary>必填：开在哪张 Target 上。一台节点可以同时开几路。</summary>
    public string TargetId { get; set; } = "";

    /// <summary>Optional: 本次会话专用的启停命令。节点决定是替换还是叠加。</summary>
    public string? StartCommand { get; set; }
    public string? StopCommand { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? Fps { get; set; }
    public int? BitrateKbps { get; set; }
    public string? Codec { get; set; }
    public bool? Hdr { get; set; }

    /// <summary>"extend" / "only" when the chosen display is one the node has
    /// switched off (a virtual screen, an empty output). Ignored for a display
    /// that is already on the desktop.</summary>
    public string? VirtualDisplay { get; set; }
}

public class StartSessionResponse
{
    public string SessionId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string ViewerId { get; set; } = "";
    public string Role { get; set; } = "";
    public TurnDto Turn { get; set; } = new();
    public IceDto Ice { get; set; } = new();
    public string WsUrl { get; set; } = "";

    /// <summary>What the node actually encoded with — not what was asked for.
    /// The browser must build its decoder from this one.</summary>
    public string Codec { get; set; } = "";
    public string Encoder { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
}

public class ShareRequest
{
    public string SessionId { get; set; } = "";
    public string Role { get; set; } = "viewer";
    public int TtlSeconds { get; set; } = 8 * 3600;
}

public class ShareResponse
{
    public string Url { get; set; } = "";
    public string Pin { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
}







