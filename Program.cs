// Error / ErrorWhen / ErrorWhenNull / ErrorWhenFalse are used everywhere, so the
// static import is project-wide rather than a line in every file. The two
// folders this project is organised around are imported the same way.
global using static SimApi.Helpers.SimApiError;
global using YuYou.Gateway.Helpers;
global using YuYou.Gateway.Models;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SimApi;
using YuYou.Gateway;

var builder = WebApplication.CreateBuilder(args);

// The database lives under data/ next to the application, never in the working
// directory: a service started from C:\Windows\System32 must still find it, and
// a relative "Data Source=" would put it wherever the process started.
builder.Services.AddDbContext<YuyouDb>(options =>
    options.UseSqlite(ResolveSqlite(builder.Configuration, builder.Environment.ContentRootPath)));

// wsUrl 在没配 Gateway:PublicUrl 时要从这次请求推断（SessionResponseHelper）。
builder.Services.AddHttpContextAccessor();

builder.Services.AddSingleton<PasswordHelper>();

// ── 管理员：唯一一个，在配置文件里，不进数据库 ─────────────────────────────────
//
// 数据库只存普通用户。管理员是部署者而不是账号：它不该出现在用户列表里、不该被
// "改角色/停用"碰到，也不该需要一条数据库记录才能在第一次启动时登录。
//
// 读配置一律直接走 IConfiguration（AdminHelper 里），不建 Options 类 ——
// 三个字符串不值得一个类型来承载。
builder.Services.AddSingleton<AdminHelper>();

// ── 节点准入：所有节点共用一个 token ─────────────────────────────────────────
//
// token 只回答"能不能连"，"是哪台机器"靠节点自报的 X-Node-Id（第一次启动时生成）。
// 分开之后，加一台机器不用先在网关上配任何东西。

builder.Services.AddSingleton<NodeRegistryHelper>();
builder.Services.AddSingleton<ViewerRegistryHelper>();
builder.Services.AddSingleton<TicketHelper>();

// ── STUN / TURN / Relay ───────────────────────────────────────────────────────
//
// 两个顶层数组：Stuns 只要地址，Turns 要地址 + 凭证（协议文档 §10.3）。
// 另外两套地址回答的不是同一个问题，别混：
//   Relay:Host/Stun    —— 中继自己问"我的公网地址是多少"（advertise IP）→ 归 yuyou-relay
//   Stuns/Turns        —— 下发给 Node 和 Viewer 的"你连谁去建连"
// ── Relay 清单 ───────────────────────────────────────────────────────────────
//
// 一个字符串数组，一行一条（规则见 IceOptions）：
//   "host:port"        → STUN
//   "host:port,secret" → TURN
// Gateway 只做"签发 + 下发"，不探测中继、不算端口、不替客户端决定走哪条路。
var iceOptions = IceOptions.From(builder.Configuration);

builder.Services.AddSingleton(iceOptions);
builder.Services.AddSingleton<TurnCredentialHelper>();
builder.Services.AddSingleton<SessionHelper>();
builder.Services.AddSingleton<SessionResponseHelper>();
builder.Services.AddSingleton<WallpaperCacheHelper>();

// Gateway 不管中继跑在哪、也不管它活没活着：TURN 一个字节都不在这个进程里，
// 而且现在连"问它 advertise"这一步也没有了 —— 双方走标准 ICE，中继地址由客户端
// 自己从 turn: 那条 URL 解析。所以 Gateway 重启永远不掐断正在串的媒体。

// One documentation group for the whole API, applied by convention rather than
// by an attribute on every controller.
const string docGroup = "api";
builder.Services.AddControllers(options =>
    options.Conventions.Add(new ApiExplorerGroupHelper(docGroup)));

builder.Services.AddSimApi(options =>
{
    // No Redis in a private LAN deployment: the cache stays off until one is
    // configured. Tokens are SimApi's, and it works without a cache.
    var redis = builder.Configuration.GetConnectionString("Redis");
    options.EnableSimApiCache = !string.IsNullOrWhiteSpace(redis);
    if (!string.IsNullOrWhiteSpace(redis)) options.RedisConfiguration = redis;

    options.EnableSimApiAuth = true;
    options.EnableSimApiDoc = true;
    options.EnableCors = true;
    options.EnableLogger = true;
    options.EnableLowerUrl = true;

    options.ConfigureSimApiDoc(doc =>
    {
        doc.DocumentTitle = "yuyou-gateway";
        doc.ApiGroups = [new(docGroup, "接口")];
    });
});

var app = builder.Build();

// 清单里写错了（给 STUN 配密钥、给 TURN 不配密钥、地址为空）是配置错误：
// 启动就说，不要等 Viewer 连不上才发现（§6.1、§11.1）。
var iceErrors = iceOptions.Validate();
if (iceErrors.Length > 0)
{
    foreach (var error in iceErrors) app.Logger.LogError("ice.misconfigured: {Message}", error);
    throw new InvalidOperationException("ice.misconfigured: " + string.Join("; ", iceErrors));
}

// 凭证是 Gateway 签、中继验，同一个密钥（§10.2）。这个密钥现在只写在 Relay
// 清单每一行自己身上 —— 没有全局的那一份，所以也没有"两处不一致"这种故障。

// 事件（无 id 的信封）在 socket 读到时就直接派发，不再等某个请求捎回来；
// 节点掉线则把它名下的会话一起收掉。
var registry = app.Services.GetRequiredService<NodeRegistryHelper>();
var sessionHelper = app.Services.GetRequiredService<SessionHelper>();
registry.EventSink = (_, envelope) => sessionHelper.OnNodeEnvelope(envelope);
registry.NodeOffline += sessionHelper.OnNodeLost;

// ── WebSockets ────────────────────────────────────────────────────────────────
//
// Registered before UseSimApi on purpose: a socket upgrade must not travel
// through the JSON exception wrapper or the response filter. Both endpoints
// speak the same envelope (Contracts.cs) and nothing else.
//
// /ws/node 由 Node 主动拨进来（它零入站），/ws/client 是观众。
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.Map("/ws/client", ClientSocket.HandleAsync);
app.Map("/ws/node", NodeSocket.HandleAsync);

app.UseSimApi();
app.MapControllers();

// ── Schema + the one account a fresh deployment needs ─────────────────────────
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();
    // 正规迁移：schema 由 Migrations/ 决定，启动时只负责"迁移到最新"。
    await db.Database.MigrateAsync();

    // EnsureCreated only builds a schema for an empty database — a deployment that
    // already has one would never see a table added later. These statements are
    // the whole migration story for now: additive, idempotent, no data touched.
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "Presets" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Presets" PRIMARY KEY,
            "UpdatedAt" TEXT NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UserId" TEXT NOT NULL,
            "Name" TEXT NOT NULL,
            "Codec" TEXT NOT NULL,
            "Height" INTEGER NOT NULL,
            "Fps" INTEGER NOT NULL,
            "BitrateKbps" INTEGER NOT NULL,
            "Hdr" INTEGER NOT NULL,
            "Scale" TEXT NOT NULL,
            "VirtualDisplay" TEXT NOT NULL,
            "StartCommand" TEXT NOT NULL,
            "StopCommand" TEXT NOT NULL
        );
        """);

    // 会话落库（HA 前提，§10.4）：内存里的 _sessions 一重启就没了，而 Node 那边
    // 还在串。没有这张表，welcome 的 resume 只能把每一路都停掉。
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "Sessions" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Sessions" PRIMARY KEY,
            "UpdatedAt" TEXT NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "SessionId" TEXT NOT NULL,
            "NodeId" TEXT NOT NULL,
            "TargetId" TEXT NOT NULL,
            "OwnerUserId" TEXT NOT NULL,
            "State" TEXT NOT NULL,
            "Codec" TEXT NOT NULL,
            "Encoder" TEXT NOT NULL,
            "Route" TEXT NOT NULL,
            "Width" INTEGER NOT NULL,
            "Height" INTEGER NOT NULL,
            "Fps" INTEGER NOT NULL,
            "KeepAliveUntil" TEXT NOT NULL
        );
        """);

    // 上一次进程留下的"还在跑"的记录，状态是没人知道的：标成 stale。resume 的
    // 判据是 hello 里 targets[].sessionId，所以被标 stale 也不影响接管。
    await db.Database.ExecuteSqlRawAsync("""
        UPDATE "Sessions" SET "State" = 'stale'
        WHERE "State" NOT IN ('stopped', 'failed', 'stale');
        """);

    // 管理员已经搬到配置文件（Admin 段），数据库只存普通用户。所以：
    //   ① 不再种子任何 admin 账号 —— 空库第一次启动也能直接登录（用配置里的那个）；
    //   ② 老库里 role<>'user' 的行清掉，然后把 Role 这一列整个删掉。
    //
    // 为什么必须删列而不是"留着不映射"：EF 当初建表时 Role 是 NOT NULL，而实体上
    // 已经没有这个属性了，INSERT 不会带它 —— 留着就是一列永远满足不了的必填项，
    // 新建用户会直接失败。
    await DropLegacyUserRoleAsync(db, app.Logger);

    scope.ServiceProvider.GetRequiredService<AdminHelper>().Validate();
}

app.Run();

// ── 授权从"节点"细化到"资源" ─────────────────────────────────────────────────


// ── Nodes.Ip：老库没有这一列 ──────────────────────────────────────────────────


// ── 删掉老的 Users.Role 列 ────────────────────────────────────────────────────

/// <summary>
/// 数据库只存普通用户，所以老的 <c>Role</c> 列要整个删掉。幂等：列不在就跳过。
///
/// SQLite 3.35+ 才有 <c>ALTER TABLE DROP COLUMN</c>，EF Core 自带的版本够。删不掉
/// 只记警告、不阻断启动 —— 但要让它可见：留着这列，新建用户会撞 NOT NULL。
/// </summary>
static async Task DropLegacyUserRoleAsync(YuyouDb db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    var opened = connection.State != System.Data.ConnectionState.Open;
    if (opened) await connection.OpenAsync();

    try
    {
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name = 'Role'";
            if (Convert.ToInt32(await probe.ExecuteScalarAsync()) == 0) return;
        }

        // 先把旧的管理员记录清掉，再删列 —— 它们本来就只该存在于配置文件里。
        await using (var purge = connection.CreateCommand())
        {
            purge.CommandText = "DELETE FROM Users WHERE Role <> 'user'";
            var removed = await purge.ExecuteNonQueryAsync();
            if (removed > 0)
                logger.LogWarning("removed {Count} legacy admin account(s) — the admin lives in appsettings.json now", removed);
        }

        await using (var drop = connection.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE Users DROP COLUMN Role";
            await drop.ExecuteNonQueryAsync();
        }

        logger.LogInformation("dropped the legacy Users.Role column — every account in the database is a normal user");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "could not drop the legacy Users.Role column — new users may fail to insert");
    }
    finally
    {
        if (opened) await connection.CloseAsync();
    }
}

// ── Nodes 表：把身份收进 Id，删掉不再有用的列 ──────────────────────────────────


// ── SQLite path resolution ────────────────────────────────────────────────────

/// <summary>
/// Turns the connection string into one that always names a real file: a relative
/// Data Source is taken from the content root, and its directory is created
/// because SQLite creates the file but never the folder.
/// </summary>
static string ResolveSqlite(IConfiguration configuration, string contentRoot)
{
    var raw = configuration.GetConnectionString("Default") ?? "Data Source=data/yuyou.db";
    var cs = new SqliteConnectionStringBuilder(raw);

    if (string.IsNullOrWhiteSpace(cs.DataSource) || cs.DataSource == ":memory:")
        return raw;

    var path = cs.DataSource;
    if (!Path.IsPathRooted(path)) path = Path.Combine(contentRoot, path);

    var directory = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

    cs.DataSource = path;
    return cs.ToString();
}

