# yuyou-gateway

**English** | [简体中文](README.zh-CN.md)

The control plane of a yuyou streaming system: one public-reachable service that authenticates viewers, keeps the registry of nodes, and brokers sessions between them. It never carries a single media byte.

## What it is

yuyou-gateway is the only component in the system that needs a public address. Everything else dials out to it:

- **Nodes** (the machines being streamed) hold one outbound WebSocket to `/ws/node`. They need no public IP, no port forwarding and no firewall rule.
- **Viewers** (browsers) connect to `/ws/client` with a ticket minted by the REST API.

The gateway's job is to introduce the two and then stay out of the way. Once a session is set up, video and audio travel directly between the node and the browser, or through a TURN relay when the network makes a direct path unusable. Either way the gateway is not in the media path, and it holds no key that could decrypt the stream.

```
                    ┌─────────────────────────────┐
   /ws/node  ──────►│        yuyou-gateway        │◄────── /ws/client
   (outbound)       │  auth · registry · sessions │        (outbound)
                    └─────────────────────────────┘
                     │                         │
             signaling only          signaling only
                     │                         │
                     ▼                         ▼
               ┌───────────┐   media   ┌─────────────┐
               │ yuyou-node│──────────►│ yuyou-web    │
               │           │  direct or│(browser)     │
               └───────────┘  via TURN └─────────────┘
```

## Design principles

### The gateway does not touch media

All bandwidth-intensive traffic bypasses the gateway. Three consequences follow:

- **Bandwidth cost stays near zero.** A gateway handles signaling only, tens of kilobytes per session.
- **The gateway is zero-knowledge.** DTLS-SRTP keys are negotiated between the node and the browser; the gateway only relays SDP. Neither the gateway nor a TURN relay can see picture content.
- **Restarting the gateway does not interrupt streams.** Media keeps flowing; the control channel reconnects.

### Force relay is a first-class path, not a fallback

On many home connections the upstream link is capped to around 3 Mbps by the ISP, which makes a direct path unusable for streaming, not merely slower. So `ForceRelay` does not mean "try direct, fall back to relay": when it is on, every viewer collects relay candidates only from the first connection attempt. There is no timeout to wait for.

### Nodes are admitted by token, identified by self-reported id

Every node shares one admission token from the configuration. Which machine a node is comes from the `X-Node-Id` header it generates on first start. Separating "may you connect" from "which machine are you" means adding a machine requires no gateway-side provisioning.

### The admin is the deployer, not an account

There is exactly one admin, defined in `appsettings.json`, and it is never stored in the database. The database holds ordinary users only. A fresh deployment can log in on first start, and the admin cannot be disabled or have its role changed by a database edit.

### Configuration errors are reported at startup

A malformed `Relay` list (a STUN entry with a secret, a TURN entry without one, `ForceRelay` without any TURN server) fails startup with a message instead of surfacing later as "viewers cannot connect".

### Sessions survive gateway restarts

Session state is persisted to SQLite. If the gateway restarts while a node is still streaming, the node's `hello` lists its live sessions and the gateway picks them up rather than tearing them down.

## Architecture

| Path | Role |
|---|---|
| `Program.cs` | Service wiring, WebSocket endpoints, migrations, startup validation |
| `Contracts.cs` | Every DTO and the WebSocket envelope shared by both sockets |
| `Ws.cs` | `/ws/node` and `/ws/client` socket loops |
| `Controllers/` | REST API under `/api/*` and `/auth/*` |
| `Helpers/` | Registry, sessions, TURN credentials, tickets |
| `Models/`, `Migrations/` | EF Core entities and migrations (SQLite) |

**REST endpoints** (all POST unless noted)

| Route | Auth | Purpose |
|---|---|---|
| `auth/login` | — | Log in, returns a token |
| `api/sessions/start` | user | Start a session on a target, returns a viewer ticket |
| `api/sessions/join` | user | Join an existing session |
| `api/sessions/active` | user | Sessions currently streaming |
| `api/sessions/stop` | user | End a session |
| `api/hosts/list` | user | Hosts with their targets, for the host list page |
| `api/hosts/stop` | user | End the stream on one host |
| `api/hosts/image` (GET) | — | Screenshot of a host |
| `api/hosts/wallpaper` | user | A host's card image |
| `api/presets/list`, `save`, `delete` | user | Streaming profiles |
| `api/shares/create`, `list`, `revoke` | user | Share links |
| `api/shares/redeem` | — | Redeem a share link (visitor, no account) |
| `api/nodes/list`, `update`, `delete`, `refresh`, `screenshot`, `config-get`, `config-set` | admin | Node management |
| `api/targets/add`, `rename`, `remove`, `link`, `power` | admin | Target management |
| `api/target/get`, `api/target/set` | admin | Read or write a target's plugin configuration |
| `api/users/*` | admin | Users and per-target permissions |

Business errors never use HTTP 4xx. Responses are SimApi's unified error object with an error code, so a client never has to parse a status text.

## Configuration

`appsettings.json`:

```json
{
  "ConnectionStrings": { "Default": "Data Source=data/yuyou.db" },
  "Node": { "Token": "<shared node admission token>" },
  "Admin": { "Username": "admin", "Password": "<change me>" },
  "Relay": [
    "stun:stun.cloudflare.com:3478",
    "turn:relay.example.com:3478,<secret shared with coturn>"
  ],
  "ForceRelay": false
}
```

| Key | Meaning |
|---|---|
| `ConnectionStrings:Default` | SQLite file. Relative paths resolve against the content root. |
| `Node:Token` | The one token all nodes must present. |
| `Admin:Username`, `Admin:Password` | The single admin account. |
| `Relay` | ICE servers handed to nodes and viewers, one per line. `host:port` is STUN; `host:port,secret` is TURN. An optional `stun:` / `turn:` / `turns:` prefix selects the scheme. |
| `ForceRelay` | When `true`, every viewer uses relay candidates only. Requires at least one TURN entry. |

The TURN secret must match the `static-auth-secret` of the coturn instance. The gateway signs short-lived credentials from it; it never stores them.

A `ConnectionStrings:Redis` entry, if present, enables SimApi's cache. It is optional.

## Run locally

Requires .NET 10 SDK.

```powershell
cd yuyou-gateway
dotnet run --no-launch-profile --urls http://0.0.0.0:5141
```

The database file is created under `data/` on first start. Swagger UI is served by SimApi (see its `EnableSimApiDoc` option).

Before exposing it publicly: change `Admin:Password` and `Node:Token`, put the gateway behind TLS, and add at least one TURN entry if `ForceRelay` is on.

## Contributing

- Follow the conventions already in the code: primary constructors, collection expressions `[]`, a single SimApi error object for business errors, `[SimApiAuth]` with the minimum required role, DTO names ending in `Dto` for wire types.
- Keep the media path out of this process. A change that makes video or audio flow through the gateway contradicts the core design.
- Comments in the codebase explain *why* rather than *what*; keep that style. Code comments and identifiers are English; doc comments may be Chinese.
- Open an issue before a large change so the approach can be agreed on first.

## Related

- [yuyou-node](https://github.com/yuyou-gamestream/yuyou-node) — the node that dials in
- [yuyou-web](https://github.com/yuyou-gamestream/yuyou-web) — the browser client

## Licence

[MIT](LICENSE)
