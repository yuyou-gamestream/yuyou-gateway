using System.Security.Cryptography;
using System.Text;

namespace YuYou.Gateway.Helpers;

// ── Relay：下发给 Node 和 Viewer 的 ICE 服务器清单（§10.3）─────────────────────
//
// 一行一条，写在一个数组里。判断规则只有一条：**有密钥就是 TURN，没有就是 STUN**。
//
//   "192.168.255.195:3478"                            → STUN（只帮双方发现公网映射）
//   "192.168.255.195:3478,yuyou-dev-secret-change-me"  → TURN（真正搬包，密钥用来签临时凭证）
//
// scheme 前缀可写可不写（stun:/turn:/turns:）。写错了（比如给 STUN 配密钥、给 TURN
// 不配密钥）启动时就报错，不会带病跑起来。
//
// **Gateway 不关心中继跑在哪**：它不探测、不算端口、不做任何"没配就用某台"的推断。
// 清单里有什么就发什么，打开配置就看得见。中继（coturn）只共享一件事：密钥要一致
// —— 这里签，那边验。

public sealed class IceOptions
{
    /// <summary>配置里的原始行。解析结果见 <see cref="Entries"/>。</summary>
    public string[] Relay { get; set; } = [];

    /// <summary>
    /// 强制中继。运营商限制上行时（直连只有 3 Mbps），直连不是"稍慢一点"而是不可用，
    /// 所以这不是"先试直连、失败了再兜底"的开关：开了之后每个观众从第一次连接起
    /// 就只走中继（Node 侧 iceTransportPolicy=relay），不浪费一次直连尝试。
    /// </summary>
    public bool ForceRelay { get; set; }

    /// <summary>
    /// 从配置读：`Relay` 是一个字符串数组，一行一条；`ForceRelay` 是同级的布尔值。
    /// </summary>
    public static IceOptions From(IConfiguration configuration) => new()
    {
        Relay = configuration.GetSection("Relay").Get<string[]>() ?? [],
        ForceRelay = configuration.GetValue("ForceRelay", false),
    };

    /// <summary>
    /// TURN 临时凭证的有效期。固定 8 小时：比任何一条会话都长，且短到泄露了也会
    /// 自己作废。不留配置项——它从来不是一个需要按部署调的参数。
    /// </summary>
    public const int CredentialTtlSeconds = 8 * 3600;

    private List<IceEntry>? _entries;

    /// <summary>解析后的清单。无效行被跳过，问题由 <see cref="Validate"/> 报出来。</summary>
    public IReadOnlyList<IceEntry> Entries => _entries ??= ParseRelay();

    /// <summary>
    /// 启动时校验。等 Viewer 连不上才发现，比启动就报错难查一个量级（§6.1）。
    /// </summary>
    public string[] Validate()
    {
        var errors = new List<string>();

        foreach (var line in Relay)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!TryParse(line, out _, out var error)) errors.Add($"{line.Trim()} — {error}");
        }

        // 强制中继而没有 TURN：每个观众都连不上（relay 策略下没有中继就没有候选），
        // 这是最该在启动时说清楚的一种配置错误。
        if (ForceRelay && !Entries.Any(e => e.IsTurn))
            errors.Add("ForceRelay=true 但 Relay 里没有 TURN 项 —— 强制中继需要至少一条 host:port,secret");

        return errors.ToArray();
    }

    private List<IceEntry> ParseRelay()
    {
        var entries = new List<IceEntry>();

        foreach (var line in Relay)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (TryParse(line, out var entry, out _)) entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    /// "host:port" / "host:port,secret"，可选前缀 stun:/turn:/turns:。
    ///
    /// 按第一个逗号切分，所以密钥里带逗号也没关系。前缀按第一个冒号前的词判断——
    /// "192.168.255.195:3478" 的第一段是 IP，不是 scheme，自然不会误判。
    /// </summary>
    private static bool TryParse(string line, out IceEntry entry, out string error)
    {
        entry = null!;
        error = "";

        var text = line.Trim();
        if (text.Length == 0) { error = "空行"; return false; }

        var comma = text.IndexOf(',');
        var urlPart = (comma < 0 ? text : text[..comma]).Trim();
        var secret = comma < 0 ? "" : text[(comma + 1)..].Trim();

        var scheme = "";
        var firstColon = urlPart.IndexOf(':');
        if (firstColon > 0)
        {
            var head = urlPart[..firstColon].ToLowerInvariant();
            if (head is "stun" or "turn" or "turns")
            {
                scheme = head;
                urlPart = urlPart[(firstColon + 1)..].Trim();
            }
        }

        if (urlPart.Length == 0) { error = "缺少地址"; return false; }

        // 有密钥 = TURN；显式写了 stun: 却没有密钥 = STUN；显式写了 turn: 却没密钥 = 配置错。
        var isTurn = scheme is "turn" or "turns" || (scheme.Length == 0 && secret.Length > 0);

        if (!isTurn && secret.Length > 0) { error = "STUN 不需要密钥（写成 host:port 即可）"; return false; }
        if (isTurn && secret.Length == 0) { error = "TURN 需要密钥（写成 host:port,secret）"; return false; }

        var finalScheme = scheme.Length > 0
            ? scheme
            : isTurn ? "turn" : "stun";

        entry = new IceEntry([$"{finalScheme}:{urlPart}"], secret);
        return true;
    }
}

/// <summary>
/// 解析好的一条：地址 + 密钥（空 = STUN）。地址一定带 scheme，因为那是
/// <c>RTCIceServer.urls</c> 唯一认的写法。
/// </summary>
public sealed record IceEntry(string[] Urls, string SharedSecret)
{
    public bool IsTurn => SharedSecret.Length > 0;
}

/// <summary>
/// 按清单逐条签发。
///
/// coturn `use-auth-secret`：username 是 "<expiryUnix>:<identity>"，密码是
/// base64(HMAC-SHA1(secret, username))，天然短命，泄露了也会自己作废。
///
/// 每条 TURN 行用自己的密钥现算 —— 内网一台、公网一台，密钥本来就不该通用。
/// </summary>
public sealed class TurnCredentialHelper(IceOptions ice, ILogger<TurnCredentialHelper> log)
{
    public IceOptions Ice => ice;

    /// <summary>
    /// 给 Node 和 Viewer 用的服务器列表。策略跟随全局配置：<see cref="IceOptions.ForceRelay"/>
    /// 打开时为 relay，否则为 all。
    /// </summary>
    public IceDto MintIce(string identity, int? ttlSeconds = null)
    {
        var servers = new List<IceServerDto>();

        foreach (var entry in ice.Entries)
        {
            if (!entry.IsTurn)
            {
                servers.Add(new IceServerDto { Urls = entry.Urls });
                continue;
            }

            // 一次算出来再签：MintUsername 里读的是当前时间，调两次可能跨秒，
            // 那 username 和 password 就对不上了 —— 每个 allocation 都 401。
            var user = MintUsername(identity, ttlSeconds ?? IceOptions.CredentialTtlSeconds);

            servers.Add(new IceServerDto
            {
                Urls = entry.Urls,
                Username = user,
                Credential = MintPassword(entry.SharedSecret, user),
            });
        }

        // TURN 服务器协议上必然也答 Binding（RFC 5766 建立在 STUN 之上，它的 relay
        // 端口还要响应 ICE 的连通性检查）。但浏览器是按 scheme 分角色的：给了 turn:
        // 它只会 allocate，不会顺手去收集 srflx。所以这里替它补一条同地址的 stun，
        // 让清单里写一条 TURN 就能同时拿到 relay 和 srflx 两种候选。
        // turns: 是 TCP/TLS，UDP 的 Binding 打不过去，不补。
        AddImplicitStuns(servers, log);

        if (servers.Count == 0)
            log.LogWarning("ice: Relay 里没有可用的服务器 — {Identity} 只能靠 host candidate", identity);

        return new IceDto { Servers = servers.ToArray(), Policy = ice.ForceRelay ? "relay" : "all" };
    }

    /// <summary>
    /// Viewer 侧的旧形状（`assigned.turn`）：从同一份清单里挑出第一条 TURN 和第一条
    /// STUN 投影过去。老前端只认这个形状，所以它还得在；新代码读 `assigned.ice`。
    /// </summary>
    public TurnDto MintTurn(string identity, int? ttlSeconds = null)
    {
        var minted = MintIce(identity, ttlSeconds);

        var turn = minted.Servers.FirstOrDefault(s => s.Username is not null);
        var stun = minted.Servers.FirstOrDefault(s => s.Username is null);

        return new TurnDto
        {
            Url = turn?.Urls.FirstOrDefault() ?? "",
            // 没有 STUN 项就拿 TURN 那条地址换个 scheme：中继对 Binding 也应答，
            // 同一台服务器、同一个端口，不需要第二条配置。
            Stun = stun?.Urls.FirstOrDefault() ?? AsStun(turn?.Urls.FirstOrDefault()),
            User = turn?.Username ?? "",
            Pass = turn?.Credential ?? "",
        };
    }

    /// <summary>
    /// 给每条 UDP 的 TURN 补一条同 host:port 的 STUN（已经有的不重复补）。
    ///
    /// 这条推断是协议保证的，不是猜：TURN 服务器必须答 Binding。补进去只会多一个
    /// srflx 候选，不会有害；不补的话，清单里只写 TURN 的部署就永远拿不到 srflx，
    // 跨网段直连全退化成中继。
    /// </summary>
    private static void AddImplicitStuns(List<IceServerDto> servers, ILogger log)
    {
        var known = servers.Where(s => s.Username is null)
                           .SelectMany(s => s.Urls)
                           .Select(HostPort)
                           .Where(hp => hp.Length > 0)
                           .ToHashSet();

        foreach (var turn in servers.Where(s => s.Username is not null).ToArray())
        {
            foreach (var url in turn.Urls)
            {
                // turns: 走 TCP/TLS，UDP 的 Binding 不通，补了也没用。
                if (!url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)) continue;

                var hostPort = HostPort(url);
                if (hostPort.Length == 0 || !known.Add(hostPort)) continue;

                servers.Add(new IceServerDto { Urls = ["stun:" + hostPort] });
                log.LogInformation("ice: 给 {Turn} 补了一条同地址的 stun（TURN 本来就答 Binding）", url);
            }
        }
    }

    /// <summary>coturn 的 username 格式：<expiryUnix>:<identity>。</summary>
    private static string MintUsername(string identity, int ttlSeconds)
        => $"{DateTimeOffset.UtcNow.AddSeconds(ttlSeconds).ToUnixTimeSeconds()}:{identity}";

    private static string MintPassword(string secret, string username)
    {
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(secret));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(username)));
    }

    /// <summary>"turn:host:3478" → "stun:host:3478"；不是 turn 就返回空。</summary>
    private static string AsStun(string? turnUrl)
    {
        if (string.IsNullOrEmpty(turnUrl)) return "";

        if (turnUrl.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)) return "stun:" + turnUrl[6..];
        if (turnUrl.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)) return "stun:" + turnUrl[5..];
        return "";
    }

    /// <summary>"turn:host:3478?transport=udp" → "host:3478"。</summary>
    private static string HostPort(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";

        var body = url.Trim();
        var scheme = body.IndexOf(':');
        if (scheme >= 0) body = body[(scheme + 1)..];
        var query = body.IndexOf('?');
        if (query >= 0) body = body[..query];

        return body.TrimEnd('/').ToLowerInvariant();
    }
}
