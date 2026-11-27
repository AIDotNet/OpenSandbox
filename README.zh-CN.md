# OpenSandbox

<p align="center">
  <a href="./README.md">English</a> · <a href="./docs/ARCHITECTURE.md">架构文档</a> · <a href="./docs/PLATFORM_DESIGN.md">平台架构规划</a>
</p>

<p align="center">
  <a href="https://github.com/AIDotNet/OpenSandbox/stargazers">
    <img alt="GitHub stars" src="https://img.shields.io/github/stars/AIDotNet/OpenSandbox?style=social">
  </a>
  <a href="./LICENSE">
    <img alt="License" src="https://img.shields.io/badge/license-see%20LICENSE-blue">
  </a>
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4">
  <img alt="Docker" src="https://img.shields.io/badge/runtime-Docker%20Engine%20API-2496ED">
</p>

OpenSandbox 是一个基于 `.NET 10 / 11` 与原生 **Docker Engine API** 的轻量级沙箱数据面服务，提供统一的 HTTP/WebSocket API、跨平台真 PTY 终端、动态端口与通配符子域名预览、容器安全加固以及多目标框架 .NET SDK。

## 项目概览

当前仓库包含：
- `src/OpenSandbox.Abstractions`：零依赖核心抽象（`ISandboxRuntime`、`ISandboxStore`）、领域模型与领域异常
- `src/OpenSandbox.Contracts`：零依赖共享 HTTP API 契约 DTO
- `src/OpenSandbox.Runtime.Docker`：基于原生 **Docker Engine REST API** 的沙箱运行时（Unix Socket / Named Pipe / TCP、自动拉取镜像、安全基线加固、宿主机卷白名单、动态容器 IP 端口解析、跨平台真 PTY 与 Resize、内存 TAR 文件传输、stdout+stderr 合并日志与 Docker Events 实时流）
- `src/OpenSandbox.Store.FileSystem`：带内存缓存与原子文件替换的本地 JSON 元数据存储
- `src/OpenSandbox.Server`：ASP.NET Core Minimal API 与 YARP 反向代理数据面服务端（路径代理与子域名预览、常量时间鉴权、全局异常映射、Docker Events 实时状态同步与过期清理）
- `src/OpenSandbox.ControlPlane`：多租户、多节点平台控制面（节点注册与两阶段调度器、通用参数化模板与远程文件注入、模板预热池 Warm Pool、容器快照、跨节点子域名预览网关与自动唤醒、租户配额、Scoped RBAC API Key / OIDC SSO、SQLite/PostgreSQL 持久化、审计日志与 Prometheus `/metrics`）
- `web`：React 19 + TypeScript + Vite + Tailwind CSS v4 平台管理控制台 SPA（构建后由 `OpenSandbox.ControlPlane` 自动托管）
- `deploy`：Docker Compose 一键编排栈（`ControlPlane` + `Server` + `PostgreSQL 17` + `Prometheus`）
- `sdks/dotnet/OpenSandbox.Sdk`：多目标框架 .NET SDK（`netstandard2.1;net8.0;net10.0;net11.0`）
- `samples/dotnet/OpenSandbox.Sample`：SDK 可运行示例
- `tests/OpenSandbox.Sdk.Tests`、`tests/OpenSandbox.Server.Tests`、`tests/OpenSandbox.ControlPlane.Tests`：不依赖 Docker 的 xUnit 自动化测试

完整分层架构请参阅 [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md)；面向团队内部托管型应用与工作台平台的控制面架构设计（多节点调度、通用模板、子域名预览与多租户治理）请参阅 [docs/PLATFORM_DESIGN.md](./docs/PLATFORM_DESIGN.md)。

## 快速开始

### 环境要求

- `.NET SDK 11.0+`（见 `global.json`）
- 运行中的 Docker Daemon（通过 `/var/run/docker.sock`、Windows Named Pipe 或 `DOCKER_HOST` 连接；构建与单测不依赖 Docker，且服务端容器无需安装 `docker` CLI）

### 启动沙箱服务端

```bash
dotnet run --project src/OpenSandbox.Server -f net11.0
```

默认开发地址（`launchSettings.json`）：`http://localhost:5237`
- OpenAPI 文档：`http://localhost:5237/openapi/v1.json`
- 健康检查：`http://localhost:5237/health`

## 开发与测试

```bash
dotnet build OpenSandbox.slnx
dotnet test OpenSandbox.slnx
dotnet run --project samples/dotnet/OpenSandbox.Sample -f net11.0
```

## 许可证

请参阅 [LICENSE](./LICENSE)。
