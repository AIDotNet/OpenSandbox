# OpenSandbox Architecture

本文档描述 OpenSandbox 仓库的分层架构、项目依赖关系、核心数据流及部署拓扑。

## 1. 总体分层架构

```mermaid
flowchart TB
    subgraph Clients["客户端与控制台"]
        Web["OpenClaw Web Console<br/>(React 19 + Vite + Tailwind + shadcn/ui)"]
        SDK["OpenSandbox.Sdk<br/>(.NET multi-target: netstandard2.1 / net8.0 / net10.0)"]
        Samples["Samples<br/>(OpenSandbox.Sample / OpenClaw.Sample)"]
    end

    subgraph ControlPlane["控制面 (OpenClaw)"]
        OpenClaw["OpenSandbox.OpenClaw<br/>(ASP.NET Core + Cookie Auth + SQLite/EF Core)<br/>Endpoints: Auth / Admin / Deployments / ContainerFiles / Streams"]
    end

    subgraph SharedContracts["共享协议层"]
        Contracts["OpenSandbox.Contracts<br/>(零外部依赖 HTTP DTOs)"]
    end

    subgraph DataPlane["沙箱服务端 (Sandbox Server)"]
        Server["OpenSandbox.Server<br/>(ASP.NET Core Minimal API + YARP Forwarder)<br/>Middleware: ApiKeyAuthenticationMiddleware<br/>Endpoints: Sandboxes / Files / Streams & Proxy"]
    end

    subgraph Core["核心抽象层"]
        Abstractions["OpenSandbox.Abstractions<br/>(零依赖: ISandboxRuntime / ISandboxStore / Models)"]
    end

    subgraph Infrastructure["基础设施实现层"]
        Docker["OpenSandbox.Runtime.Docker<br/>(Docker CLI + ConPTY + NetworkPolicy)"]
        FileStore["OpenSandbox.Store.FileSystem<br/>(本地 JSON 文件持久化)"]
    end

    Web -->|HTTP / WebSocket| OpenClaw
    Samples --> SDK
    SDK -->|HTTP / WebSocket| Server
    OpenClaw -->|HTTP / WebSocket via OpenSandboxGateway| Server

    OpenClaw --> Contracts
    Server --> Contracts
    Server --> Abstractions
    Server --> Docker
    Server --> FileStore
    Docker --> Abstractions
    FileStore --> Abstractions
```

## 2. 项目职责与依赖矩阵

| 目录 / 项目 | 目标框架 | 职责 | 内部项目依赖 |
| --- | --- | --- | --- |
| `src/OpenSandbox.Abstractions` | `net10.0` | 核心运行时与存储抽象（`ISandboxRuntime`、`ISandboxStore`）、领域模型与状态常量 `SandboxStateNames` | 无（保持零依赖） |
| `src/OpenSandbox.Contracts` | `net10.0` | 服务端对外 HTTP API 契约 DTO（沙箱、端点、执行、日志、文件），供服务端与控制面共享 | 无（保持零依赖） |
| `src/OpenSandbox.Runtime.Docker` | `net10.0` | 基于本地 `docker` CLI 的容器生命周期、资源统计、命令执行、文件操作、网络策略、日志流与终端会话（含 Windows ConPTY）实现 | `OpenSandbox.Abstractions` |
| `src/OpenSandbox.Store.FileSystem` | `net10.0` | 基于单 JSON 文件的沙箱元数据持久化实现 | `OpenSandbox.Abstractions` |
| `src/OpenSandbox.Server` | `net10.0` | 沙箱数据面 HTTP / WebSocket 服务端：鉴权中间件、沙箱与文件 API、WebSocket 终端/日志、YARP 反向代理与过期清理后台服务 | `Abstractions`, `Contracts`, `Runtime.Docker`, `Store.FileSystem` |
| `OpenClaw/OpenSandbox.OpenClaw` | `net10.0` | 多用户沙箱控制面：用户/角色管理、沙箱节点管理、模板与版本管理、部署编排、工作区文件代理与 WebSocket 桥接 | `OpenSandbox.Contracts` |
| `OpenClaw/web` | Node / Vite | OpenClaw 控制面前端 SPA，构建产物（`dist/`）由 `OpenSandbox.OpenClaw` 托管 | 无 |
| `sdks/dotnet/OpenSandbox.Sdk` | `netstandard2.1;net8.0;net10.0` | 独立可发布的 .NET 客户端 SDK（API Key / Bearer 鉴权、HttpClient + DI 扩展、WebSocket URI 构建） | 无 |
| `samples/dotnet/*` | `net10.0` | SDK 与 OpenClaw 端到端使用示例 | `OpenSandbox.Sdk` |
| `tests/OpenSandbox.Sdk.Tests` | `net10.0` | 基于 `TestServer` 的无 Docker 自动化测试 | `OpenSandbox.Sdk` |

## 3. 服务端模块化布局

### `src/OpenSandbox.Server`

- `Program.cs`：仅负责应用装配与管道顺序编排。
- `Extensions/ServiceCollectionExtensions.cs`：集中注册 Options、Store、Runtime、YARP Forwarder、后台清理服务与 OpenAPI。
- `Middleware/ApiKeyAuthenticationMiddleware.cs`：统一校验 `/v1/*` 请求（支持签名代理 URL、`OPEN-SANDBOX-API-KEY` / `OPEN_SANDBOX_API_KEY` 与 `Authorization: Bearer`；当 `Tokens` 为空时放行）。
- `Endpoints/`：
  - `SandboxEndpoints.cs`：健康检查外的核心沙箱 CRUD、状态控制（pause/resume/restart/renew）、exec、stats、logs 与 endpoint 查询。
  - `SandboxFileEndpoints.cs`：沙箱内文件列表、读写、目录创建、移动、复制与删除。
  - `SandboxStreamEndpoints.cs`：终端 WebSocket、日志流 WebSocket 与 YARP HTTP/WS 端口代理。
  - `RequestQueryParser.cs`：查询参数解析工具。
- `Proxy/`：`SignedProxyUrlService`（HMAC 签名代理 URL）与 `SandboxProxyTransformer`。
- `Services/`：`OpenSandboxService` 与 `SandboxExpirationBackgroundService`。

### `OpenClaw/OpenSandbox.OpenClaw`

- `Program.cs`：应用启动、静态前端托管、管理员初始化与端点注册。
- `Extensions/ServiceCollectionExtensions.cs`：SQLite EF Core、DataProtection 密钥持久化、Cookie 鉴权、`AdminOnly` 策略、CORS 与业务服务注册。
- `Endpoints/`：
  - `AuthEndpoints.cs`：`/api/meta` 与登录/登出/当前用户接口。
  - `AdminEndpoints.cs`：`/api/admin/*`（用户、沙箱节点、系统设置、模板与版本）。
  - `DeploymentEndpoints.cs`：用户可见节点/模板、部署 CRUD 与日志拉取。
  - `ContainerFileEndpoints.cs`：受工作区边界约束的容器文件操作接口。
  - `ContainerStreamEndpoints.cs`：终端/日志 WebSocket 桥接与一次性终端访问票据接口。
  - `EndpointHelpers.cs`：用户解析、权限检查与上游 WebSocket 桥接复用逻辑。
- `Services/`：`DeploymentService`、`OpenSandboxGateway`、`WorkspacePathResolver`、`TerminalAccessTicketService`、`AdminBootstrapper`、`PasswordService`、`SecretProtector`、`SandboxServerHealthBackgroundService`。
- `Domain/` & `Data/`：EF Core 实体与 `OpenClawDbContext`。

## 4. 关键运行时与安全机制

1. **网络隔离（`networkPolicy.defaultAction`）**
   - `Allow`（默认）：普通 Docker bridge 网络并按 `DockerRuntime:PublishedPorts` 白名单发布端口。
   - `Deny`：`--network none`，不发布宿主机端口。
   - `Internal`：加入共享 `--internal` 网络（默认 `opensandbox-internal`），禁止外网出站。
2. **服务端代理与签名 URL**
   - `GET /v1/sandboxes/{id}/endpoints/{port}?useServerProxy=true` 返回带 `ose` / `oss` HMAC 签名参数的 `/v1/sandboxes/{id}/proxy/{port}/...` 地址，由 `SignedProxyUrlService` 校验有效期与签名。
3. **OpenClaw 工作区边界与终端票据**
   - 容器文件接口通过 `WorkspacePathResolver` 规范化路径并限制在模板快照的 `workspaceMountPath` 之内。
   - 终端直连链接通过 `TerminalAccessTicketService` 签发短期一次性票据（默认 2 分钟有效），消费即失效。

## 5. 默认端口与部署

- **开发环境**：
  - `OpenSandbox.Server`：`http://localhost:5237`（OpenAPI：`/openapi/v1.json`，健康检查：`/health`）
  - `OpenSandbox.OpenClaw`：`http://localhost:5091`（Swagger UI：`/swagger`）
  - `OpenClaw/web`：Vite 开发服务器，默认将 `/api` 代理到 `http://localhost:5091`
- **容器部署**：
  - 两个 `Dockerfile` 均基于 `.NET 10` 镜像并在容器内监听 `http://+:8080`。
  - `OpenClaw/docker-compose.yml` 将控制面映射至宿主机 `8088:8080`。
