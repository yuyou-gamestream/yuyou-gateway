# yuyou-gateway

[English](README.md) | **简体中文**

yuyou 串流系统的控制面：一个有公网地址的服务，负责鉴权、维护节点登记、在观众和节点之间编排会话。它从不经手任何媒体数据。

## 它是什么

yuyou-gateway 是整个系统里唯一需要公网地址的组件，其他组件都主动连它：

- **节点**（被串流的机器）通过一条主动发起的 WebSocket 连到 `/ws/node`。它们不需要公网 IP、不需要端口映射、不需要防火墙入站规则。
- **观众**（浏览器）用 REST API 签发的票据连到 `/ws/client`。

网关的职责是把两边介绍认识，然后退场。会话建立后，音视频在节点和浏览器之间直接传输；当网络让直连不可用时，则经过 TURN 中继。无论哪条路，网关都不在媒体路径上，也没有能解密流的密钥。

```
                    ┌─────────────────────────────┐
   /ws/node  ──────►│        yuyou-gateway        │◄────── /ws/client
   (主动出站)        │  鉴权 · 登记 · 会话编排      │        (主动出站)
                    └─────────────────────────────┘
                     │                         │
                   仅信令                      仅信令
                     │                         │
                     ▼                         ▼
               ┌───────────┐   媒体    ┌─────────────┐
               │ yuyou-node│──────────►│ yuyou-web    │
               │           │ 直连或经   │(浏览器)      │
               └───────────┘ TURN 中继 └─────────────┘
```

## 设计理念

### 网关不碰媒体

所有大流量都不经过网关，带来三个结果：

- **带宽成本接近零。** 网关只处理信令，每路会话只有几十 KB/s。
- **网关是零知识的。** DTLS-SRTP 密钥由节点和浏览器协商，网关只转发 SDP。网关和 TURN 中继都看不到画面内容。
- **重启网关不会中断串流。** 媒体照常传输，控制通道重连即可。

### 强制中继是一条正式路径，不是兜底

很多家庭宽带的上行被运营商限制在 3 Mbps 左右，这时直连不是"慢一点"而是不可用。所以 `ForceRelay` 的含义不是"先试直连、失败再中继"：打开后，每个观众从第一次连接起就只收集中继候选，不需要等待直连超时。

### 节点凭 token 准入，凭自报的 id 区分

所有节点共用配置里的同一个准入 token。一台节点是哪台机器，由它首次启动时生成的 `X-Node-Id` 决定。把"能不能连"和"你是哪台"分开之后，新增一台机器不需要在网关侧做任何配置。

### 管理员是部署者，不是账号

管理员只有一个，定义在 `appsettings.json` 里，永远不进数据库。数据库只存普通用户。全新部署首次启动就能登录，管理员也不会被"改角色/停用"这类数据库操作影响。

### 配置错误在启动时报告

`Relay` 清单写错（给 STUN 配了密钥、给 TURN 没配密钥、开了 `ForceRelay` 却没有 TURN）会在启动时直接报错，而不是等到观众连不上时才发现。

### 会话在网关重启后仍然存活

会话状态持久化到 SQLite。网关重启时如果节点还在串流，节点在 `hello` 里会报出活跃会话，网关据此接管，而不是把它们全部停掉。

## 架构

| 路径 | 职责 |
|---|---|
| `Program.cs` | 服务装配、WebSocket 端点、迁移、启动校验 |
| `Contracts.cs` | 所有 DTO 和两个 socket 共用的信封格式 |
| `Ws.cs` | `/ws/node` 与 `/ws/client` 的 socket 循环 |
| `Controllers/` | `/api/*` 与 `/auth/*` 下的 REST API |
| `Helpers/` | 登记、会话、TURN 凭证、票据 |
| `Models/`、`Migrations/` | EF Core 实体与迁移（SQLite） |

**REST 端点**（除注明外均为 POST）

| 路由 | 权限 | 用途 |
|---|---|---|
| `auth/login` | — | 登录，返回 token |
| `api/sessions/start` | 用户 | 在一个资源上开始会话，返回观众票据 |
| `api/sessions/join` | 用户 | 加入已有会话 |
| `api/sessions/active` | 用户 | 正在串流的会话 |
| `api/sessions/stop` | 用户 | 结束会话 |
| `api/hosts/list` | 用户 | 主机及其资源，供主机列表页使用 |
| `api/hosts/stop` | 用户 | 结束某一台主机上的串流 |
| `api/hosts/image`（GET） | — | 主机截图 |
| `api/hosts/wallpaper` | 用户 | 主机的卡片图 |
| `api/presets/list`、`save`、`delete` | 用户 | 串流档位 |
| `api/shares/create`、`list`、`revoke` | 用户 | 分享链接 |
| `api/shares/redeem` | — | 兑换分享链接（无账号的访客） |
| `api/nodes/list`、`update`、`delete`、`refresh`、`screenshot`、`config-get`、`config-set` | 管理员 | 节点管理 |
| `api/targets/add`、`rename`、`remove`、`link`、`power` | 管理员 | 资源管理 |
| `api/target/get`、`api/target/set` | 管理员 | 读写资源的插件配置 |
| `api/users/*` | 管理员 | 用户与按资源的授权 |

业务错误不使用 HTTP 4xx，而是返回 SimApi 统一错误对象里的错误码，客户端不需要解析状态文本。

## 配置

`appsettings.json`：

```json
{
  "ConnectionStrings": { "Default": "Data Source=data/yuyou.db" },
  "Node": { "Token": "<所有节点共用的准入 token>" },
  "Admin": { "Username": "admin", "Password": "<请修改>" },
  "Relay": [
    "stun:stun.cloudflare.com:3478",
    "turn:relay.example.com:3478,<与 coturn 共享的密钥>"
  ],
  "ForceRelay": false
}
```

| 键 | 含义 |
|---|---|
| `ConnectionStrings:Default` | SQLite 文件。相对路径相对于内容根目录解析。 |
| `Node:Token` | 所有节点必须出示的同一个 token。 |
| `Admin:Username`、`Admin:Password` | 唯一的管理员账号。 |
| `Relay` | 下发给节点和观众的 ICE 服务器，一行一条。`host:port` 是 STUN，`host:port,secret` 是 TURN。可加 `stun:` / `turn:` / `turns:` 前缀指定协议。 |
| `ForceRelay` | 为 `true` 时所有观众只使用中继候选。需要至少一条 TURN。 |

TURN 密钥必须和 coturn 的 `static-auth-secret` 一致。网关用它签发短期凭证，自己不保存凭证。

如果配置了 `ConnectionStrings:Redis`，SimApi 的缓存会启用。这一项是可选的。

## 本地运行

需要 .NET 10 SDK。

```powershell
cd yuyou-gateway
dotnet run --no-launch-profile --urls http://0.0.0.0:5141
```

首次启动时会在 `data/` 下创建数据库文件。Swagger UI 由 SimApi 提供（见其 `EnableSimApiDoc` 选项）。

对公网开放之前：修改 `Admin:Password` 和 `Node:Token`，把网关放到 TLS 之后，并在开启 `ForceRelay` 时至少配置一条 TURN。

## 参与贡献

- 遵循代码里已有的约定：主构造函数、集合表达式 `[]`、业务错误用统一的 SimApi 错误对象、`[SimApiAuth]` 只给所需的最小角色、线上传输类型以 `Dto` 结尾。
- 不要让媒体经过这个进程。任何让音视频流过网关的改动都与核心设计相悖。
- 代码注释解释的是"为什么"而不是"做了什么"，请保持这种风格。代码注释和标识符用英文，文档注释可以是中文。
- 较大的改动请先开 issue，就方案达成一致后再动手。

## 相关项目

- [yuyou-node](https://github.com/yuyou-gamestream/yuyou-node) — 主动连入网关的节点
- [yuyou-web](https://github.com/yuyou-gamestream/yuyou-web) — 浏览器客户端

## 许可证

[MIT](LICENSE)
