# OpenSandbox Architecture

本文档描述 OpenSandbox 仓库的分层架构、项目依赖关系、Docker Engine API 运行时模型与安全机制。关于面向团队内部托管型应用/工作台平台的控制面架构规划（多节点调度、通用模板、子域名预览与多租户治理），请参阅 [PLATFORM_DESIGN.md](./PLATFORM_DESIGN.md)。

## 1. 总体分层架构

```mermaid
flowchart TB
    subgraph Clients["客户端与示例"]
        SDK["OpenSandbox.Sdk<br/>(.NET multi-target: netstandard2.1 / net8.0 / net10.0 / net11.0)"]
        Samples["Samples<br/>(OpenSandbox.Sample)"]
        Browser["Browser / Preview Client<br/>(路径代理 / 通配符子域名预览)"]
    end

    subgraph SharedContracts["共享协议层"]
        Contracts["OpenSandbox.Contracts<br/>(零外部依赖 HTTP DTOs)"]
    end

    subgraph DataPlane["沙箱数据面服务端 (Sandbox Server)"]
        Server["OpenSandbox.Server<br/>(ASP.NET Core Minimal API + YARP Forwarder)<br/>Middleware: GlobalException / SubdomainProxy / ApiKeyAuth<br/>Background: ExpirationCleanup / DockerEventStateSync"]
    end

    subgraph Core["核心抽象层"]
        Abstractions["OpenSandbox.Abstractions<br/>(零依赖: ISandboxRuntime / ISandboxStore / Models / Exceptions)"]
    end

    subgraph Infrastructure["基础设施实现层"]
        Docker["OpenSandbox.Runtime.Docker<br/>(原生 Docker Engine REST API + HTTP Upgrade PTY + TAR 文件传输 + Events)"]
        FileStore["OpenSandbox.Store.FileSystem<br/>(内存缓存 + 原子重命名 JSON 持久化)"]
    end

    Samples --> SDK
    SDK -->|HTTP / WebSocket| Server
    Browser -->|Signed URL / Subdomain| Server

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
| `src/OpenSandbox.Abstractions` | `net10.0;net11.0` | 核心运行时与存储抽象（`ISandboxRuntime`、`ISandboxStore`）、领域模型、领域异常与状态常量 | 无（零依赖） |
| `src/OpenSandbox.Contracts` | `net10.0;net11.0` | 服务端对外 HTTP API 契约 DTO（沙箱、端点、执行、日志、文件） | 无（零依赖） |
| `src/OpenSandbox.Runtime.Docker` | `net10.0;net11.0` | 基于原生 **Docker Engine API**（Unix Socket / Named Pipe / TCP HTTP）的容器生命周期、动态端口解析、多路复用流解帧、跨平台真 PTY、内存 TAR 文件读写与 Docker Events 流实现 | `OpenSandbox.Abstractions` |
| `src/OpenSandbox.Store.FileSystem` | `net10.0;net11.0` | 带内存缓存与原子文件替换（temp + `File.Move`）的本地 JSON 元数据存储 | `OpenSandbox.Abstractions` |
| `src/OpenSandbox.Server` | `net10.0;net11.0` | 沙箱数据面服务端：统一异常处理、通配符子域名代理、常量时间 API Key/Bearer 鉴权、HMAC 签名代理 URL、YARP 转发、Docker Events 状态同步与过期清理 | `Abstractions`, `Contracts`, `Runtime.Docker`, `Store.FileSystem` |
| `sdks/dotnet/OpenSandbox.Sdk` | `netstandard2.1;net8.0;net10.0;net11.0` | 独立可发布的 .NET 客户端 SDK | 无 |
| `samples/dotnet/OpenSandbox.Sample` | `net10.0;net11.0` | SDK 端到端使用示例 | `OpenSandbox.Sdk` |
| `tests/OpenSandbox.Sdk.Tests` | `net10.0;net11.0` | 基于 `TestServer` 的 SDK 自动化测试（无 Docker 依赖） | `OpenSandbox.Sdk` |
| `tests/OpenSandbox.Server.Tests` | `net10.0;net11.0` | 覆盖 Docker Engine Runtime、原子存储、签名与子域名代理、异常映射与事件同步的无 Docker 自动化测试 | `Abstractions`, `Contracts`, `Runtime.Docker`, `Store.FileSystem`, `Server` |

## 3. Docker Engine API 运行时与安全机制

1. **零 CLI 依赖的 Docker Engine 直连**
   - 通过 `SocketsHttpHandler` 直连 `unix:///var/run/docker.sock`（Linux/macOS）、`npipe:////./pipe/docker_engine`（Windows）或 `DOCKER_HOST` / `DockerRuntime:Endpoint`。
   - 容器化部署 `OpenSandbox.Server` 无需在镜像内安装 `docker` CLI，挂载 `/var/run/docker.sock` 即可运行。
   - 镜像缺失时收到 `404` 自动调用 `POST /images/create` 拉取并重试创建。
2. **默认容器安全基线（`DockerRuntime:Security`）**
   - 默认启用 `CapDrop: ["ALL"]`、`SecurityOpt: ["no-new-privileges:true"]`、`PidsLimit: 256`、`DisableSwap: true`（`MemorySwap == Memory`）。
   - 支持按需配置强隔离 OCI Runtime（`runsc` / `kata-runtime`）、只读根文件系统（`ReadonlyRootfs`）与默认非 root `DefaultUser`。
   - 宿主机卷挂载默认关闭，仅当配置 `DockerRuntime:AllowedHostVolumeRoots`（并经规范化绝对路径边界与防 `SubPath` 穿越校验）后允许。
3. **跨平台真 PTY 与 Resize**
   - `RunTerminalSessionAsync` 通过 Docker Engine `POST /containers/{name}/exec`（`Tty=true`）+ HTTP/1.1 `Connection: Upgrade` (`Upgrade: tcp`) 建立全双工伪终端流，客户端 `{"type":"resize","cols":C,"rows":R}` 直接调用 `POST /exec/{id}/resize`，在 Linux、macOS 与 Windows 行为一致。
4. **动态端口代理与通配符子域名预览**
   - `ResolveProxyTargetAsync` 支持 `Auto`（已发布端口优先，未预发布端口自动回退容器 IP）、`ContainerIp` 与 `PublishedPort` 三种上游解析策略，不再受限于预发布端口白名单。
   - 支持路径前缀代理（`/v1/sandboxes/{id}/proxy/{port}/...`）与通配符子域名代理（配置 `OpenSandbox:Proxy:SubdomainBaseDomain` 后签发 `https://{port}-{id}.{baseDomain}/?ose=...&oss=...`，兼容 Vite / Next.js / SPA 根路径资源）。
   - 签名 URL 通过 HMAC-SHA256 校验，并通过滑动窗口 `HttpOnly` Cookie 维持浏览器会话。
5. **实时事件同步与启动对账**
   - `SandboxStateSyncBackgroundService` 启动时通过 `ListManagedContainersAsync` 与存储对账，随后持续监听 Docker Engine `/events` NDJSON 流实时更新状态，避免 `GET /v1/sandboxes` 触发 $O(N)$ `inspect`。
