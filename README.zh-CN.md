# OpenSandbox

<p align="center">
  <a href="./README.md">English</a> · <a href="./docs/ARCHITECTURE.md">架构文档</a>
</p>

<p align="center">
  <a href="https://github.com/AIDotNet/OpenSandbox/stargazers">
    <img alt="GitHub stars" src="https://img.shields.io/github/stars/AIDotNet/OpenSandbox?style=social">
  </a>
  <a href="./LICENSE">
    <img alt="License" src="https://img.shields.io/badge/license-see%20LICENSE-blue">
  </a>
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10.0-512BD4">
  <img alt="Docker" src="https://img.shields.io/badge/runtime-Docker-2496ED">
</p>

OpenSandbox 是一个基于 `.NET 10` 与 `Docker` 的轻量级沙箱服务，提供统一的 HTTP/WebSocket API、多目标框架 .NET SDK，以及可选的多用户控制面与 React 控制台（`OpenClaw`）。

## 项目概览

当前仓库包含：
- `src/OpenSandbox.Abstractions`：零依赖核心抽象（`ISandboxRuntime`、`ISandboxStore`）与领域模型
- `src/OpenSandbox.Contracts`：零依赖共享 HTTP API 契约 DTO，供服务端与 OpenClaw 共用
- `src/OpenSandbox.Runtime.Docker`：基于 Docker CLI 的沙箱运行时（生命周期、命令执行、文件管理、日志、WebSocket 终端、网络策略）
- `src/OpenSandbox.Store.FileSystem`：基于 JSON 文件的元数据存储
- `src/OpenSandbox.Server`：ASP.NET Core Minimal API 与 YARP 反向代理服务端
- `OpenClaw/OpenSandbox.OpenClaw`：ASP.NET Core 控制面（SQLite + EF Core、Cookie 鉴权、用户/节点/模板/部署管理）
- `OpenClaw/web`：React 19 + Vite + Tailwind + shadcn/ui 管理控制台
- `sdks/dotnet/OpenSandbox.Sdk`：多目标框架 .NET SDK（`netstandard2.1;net8.0;net10.0`）
- `samples/dotnet/*`：SDK 与 OpenClaw 可运行示例
- `tests/OpenSandbox.Sdk.Tests`：基于 `TestServer` 的无 Docker 自动化测试

完整分层架构图、项目依赖矩阵与安全模型请参阅 [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md)。

## 功能

### 服务端 API

`OpenSandbox.Server` 暴露的核心接口：
- 健康检查与连通性：`GET /health`、`GET /v1/ping`
- 沙箱生命周期：`GET /v1/sandboxes`、`POST /v1/sandboxes`、`GET /v1/sandboxes/{id}`、`DELETE /v1/sandboxes/{id}`
- 状态与续期：`POST /v1/sandboxes/{id}/pause`、`POST /v1/sandboxes/{id}/resume`、`POST /v1/sandboxes/{id}/restart`、`POST /v1/sandboxes/{id}/renew-expiration`
- 命令执行与监控：`GET /v1/sandboxes/{id}/stats`、`GET /v1/sandboxes/{id}/logs`、`POST /v1/sandboxes/{id}/exec`
- 文件管理：`GET/DELETE /v1/sandboxes/{id}/files`、`GET/POST /v1/sandboxes/{id}/files/content`、`POST /v1/sandboxes/{id}/directories`、`POST /v1/sandboxes/{id}/files/move`、`POST /v1/sandboxes/{id}/files/copy`
- 端口代理与流式接口：`GET /v1/sandboxes/{id}/endpoints/{port}`、`/v1/sandboxes/{id}/proxy/{port}/...`、`/v1/sandboxes/{id}/terminal/ws`、`/v1/sandboxes/{id}/logs/ws`
- 网络隔离：`networkPolicy.defaultAction` 支持 `Allow`、`Deny`（`--network none`）与 `Internal`（无外网出站的内部桥接网络）

### .NET SDK

- API Key 与 Bearer Token 两种鉴权方式
- 沙箱列表、创建、查询、暂停、恢复、续期、删除
- 资源统计、日志拉取与命令执行
- 终端 / 日志 WebSocket URI 构建与连接
- `IServiceCollection` 扩展注册

## 快速开始

### 环境要求

- `.NET SDK 10.0+`（见 `global.json`）
- `Docker` CLI 与运行中的 Docker Daemon（仅运行沙箱需要，构建与单测不依赖 Docker）
- `Node.js 20+`（仅构建 `OpenClaw/web` 需要）

### 启动沙箱服务端

```bash
dotnet run --project src/OpenSandbox.Server
```

默认开发地址（`launchSettings.json`）：`http://localhost:5237`
- OpenAPI 文档：`http://localhost:5237/openapi/v1.json`
- 健康检查：`http://localhost:5237/health`

### 启动 OpenClaw 控制面（可选）

```bash
cd OpenClaw/web && npm ci && npm run build && cd ../..
dotnet run --project OpenClaw/OpenSandbox.OpenClaw
```

默认开发地址（`launchSettings.json`）：`http://localhost:5091`（Swagger UI：`/swagger`）。

## 配置

### `OpenSandbox`

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Tokens` | `['dev-sandbox-key']` | 允许的 API Key 或 Bearer Token（为空时关闭 `/v1/*` 鉴权） |
| `CleanupIntervalSeconds` | `30` | 清理过期沙箱的后台轮询间隔 |
| `ProxyUpstreamHost` | `127.0.0.1` | 服务端代理访问上游宿主机地址 |
| `EndpointHost` | `null` | 返回 endpoint 时可覆盖主机名 |
| `Proxy.ActivityTimeoutMinutes` | `10` | 代理请求活动超时 |
| `Proxy.SignedUrlLifetimeMinutes` | `10` | 签名代理 URL 有效期 |
| `Proxy.SignedUrlSecret` | `null` | HMAC 签名密钥（未配置时回退至首个 Token） |

### `DockerRuntime`

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `DockerCommand` | `docker` | Docker CLI 命令名或绝对路径 |
| `PublishedPorts` | `80, 443, 3000, 4173, 5000, 5050, 5173, 8000, 8080, 8081, 8787, 18789` | 创建容器时预映射到宿主机的端口列表 |
| `InternalNetworkName` | `opensandbox-internal` | `Internal` 网络策略使用的共享 Docker `--internal` 网络名 |

### `FileSystemStore`

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `StorePath` | `data/sandboxes.json` | 沙箱元数据存储文件路径 |

## 鉴权

`/v1/*` 路由支持：
- API Key 请求头：`OPEN-SANDBOX-API-KEY` 或 `OPEN_SANDBOX_API_KEY`
- Bearer Token 请求头：`Authorization: Bearer <token>`
- 面向 `/v1/sandboxes/{id}/proxy/{port}` 的 HMAC 签名代理 URL（`ose`/`oss` 查询参数）

## API 示例

### 创建沙箱

```bash
curl -X POST http://localhost:5237/v1/sandboxes \
  -H "Content-Type: application/json" \
  -H "OPEN-SANDBOX-API-KEY: dev-sandbox-key" \
  -d '{
    "image": { "uri": "nginx:latest" },
    "timeout": 600,
    "metadata": { "project": "demo" },
    "resourceLimits": { "cpu": "500m", "memory": "512Mi" },
    "networkPolicy": { "defaultAction": "Allow" }
  }'
```

### 获取代理端点

```bash
curl "http://localhost:5237/v1/sandboxes/<id>/endpoints/80?useServerProxy=true" \
  -H "OPEN-SANDBOX-API-KEY: dev-sandbox-key"
```

### 执行命令

```bash
curl -X POST http://localhost:5237/v1/sandboxes/<id>/exec \
  -H "Content-Type: application/json" \
  -H "OPEN-SANDBOX-API-KEY: dev-sandbox-key" \
  -d '{ "command": "echo hello" }'
```

## .NET SDK 示例

```csharp
using OpenSandbox.Sdk;
using OpenSandbox.Sdk.Models;

var client = new OpenSandboxClient(
    new HttpClient(),
    new OpenSandboxClientOptions
    {
        BaseUrl = "http://localhost:5237",
        AuthenticationMode = OpenSandboxAuthenticationMode.ApiKey,
        ApiKey = "dev-sandbox-key"
    });

var created = await client.CreateSandboxAsync(new CreateSandboxRequest
{
    Image = new SandboxImageReference { Uri = "nginx:latest" },
    Timeout = 600
});

var endpoint = await client.GetSandboxEndpointAsync(created.Id, 80, useServerProxy: true);
Console.WriteLine(endpoint?.Url);
```

### 使用依赖注入注册 SDK

```csharp
using OpenSandbox.Sdk;
using OpenSandbox.Sdk.Extensions;

services.AddOpenSandboxSdk(options =>
{
    options.BaseUrl = "http://localhost:5237";
    options.AuthenticationMode = OpenSandboxAuthenticationMode.ApiKey;
    options.ApiKey = "dev-sandbox-key";
});
```

## 开发

```bash
dotnet build OpenSandbox.slnx
dotnet test OpenSandbox.slnx
dotnet run --project samples/dotnet/OpenSandbox.Sample
```

示例程序环境变量：
- `OPEN_SANDBOX_BASE_URL`
- `OPEN_SANDBOX_API_KEY`
- `OPEN_SANDBOX_BEARER_TOKEN`
- `OPEN_SANDBOX_SAMPLE_MODE`

## Star 历史

[![Star History Chart](https://api.star-history.com/svg?repos=AIDotNet/OpenSandbox&type=Date)](https://star-history.com/#AIDotNet/OpenSandbox&Date)

## 许可证

请参阅 [LICENSE](./LICENSE)。
