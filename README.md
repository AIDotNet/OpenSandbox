# OpenSandbox

<p align="center">
  <a href="./README.zh-CN.md">简体中文</a> · <a href="./docs/ARCHITECTURE.md">Architecture</a>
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

OpenSandbox is a lightweight sandbox service built with `.NET 10` and `Docker`. It provides a unified HTTP/WebSocket API, a multi-target .NET SDK, and `OpenClaw`, an optional multi-user control plane with a React web console.

## Overview

This repository includes:
- `src/OpenSandbox.Abstractions`: dependency-free core abstractions (`ISandboxRuntime`, `ISandboxStore`) and domain models
- `src/OpenSandbox.Contracts`: dependency-free shared HTTP API DTOs used by both the server and OpenClaw
- `src/OpenSandbox.Runtime.Docker`: Docker CLI-based sandbox runtime (lifecycle, exec, files, logs, WebSocket terminal, network policy)
- `src/OpenSandbox.Store.FileSystem`: JSON file-based sandbox metadata store
- `src/OpenSandbox.Server`: ASP.NET Core Minimal API & YARP reverse-proxy server
- `OpenClaw/OpenSandbox.OpenClaw`: ASP.NET Core control plane (SQLite + EF Core, cookie auth, user/node/template/deployment management)
- `OpenClaw/web`: React 19 + Vite + Tailwind + shadcn/ui management console
- `sdks/dotnet/OpenSandbox.Sdk`: multi-target .NET SDK (`netstandard2.1;net8.0;net10.0`)
- `samples/dotnet/*`: runnable SDK and OpenClaw samples
- `tests/OpenSandbox.Sdk.Tests`: Docker-free xUnit tests using `TestServer`

See [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md) for the full layered architecture diagram, project dependency matrix, and security model.

## Features

### Server API

Core endpoints exposed by `OpenSandbox.Server`:
- Health & connectivity: `GET /health`, `GET /v1/ping`
- Sandbox lifecycle: `GET /v1/sandboxes`, `POST /v1/sandboxes`, `GET /v1/sandboxes/{id}`, `DELETE /v1/sandboxes/{id}`
- State & expiration: `POST /v1/sandboxes/{id}/pause`, `POST /v1/sandboxes/{id}/resume`, `POST /v1/sandboxes/{id}/restart`, `POST /v1/sandboxes/{id}/renew-expiration`
- Execution & telemetry: `GET /v1/sandboxes/{id}/stats`, `GET /v1/sandboxes/{id}/logs`, `POST /v1/sandboxes/{id}/exec`
- File management: `GET/DELETE /v1/sandboxes/{id}/files`, `GET/POST /v1/sandboxes/{id}/files/content`, `POST /v1/sandboxes/{id}/directories`, `POST /v1/sandboxes/{id}/files/move`, `POST /v1/sandboxes/{id}/files/copy`
- Networking & streams: `GET /v1/sandboxes/{id}/endpoints/{port}`, `/v1/sandboxes/{id}/proxy/{port}/...`, `/v1/sandboxes/{id}/terminal/ws`, `/v1/sandboxes/{id}/logs/ws`
- Network isolation: `networkPolicy.defaultAction` supports `Allow`, `Deny` (`--network none`), and `Internal` (shared internal bridge without outbound egress)

### .NET SDK

- API key and bearer token authentication
- Sandbox CRUD, pause/resume/renew, stats, logs, and command execution
- Terminal and logs WebSocket URI helpers & connections
- `IServiceCollection` registration extensions

## Quick Start

### Requirements

- `.NET SDK 10.0+` (see `global.json`)
- `Docker` CLI with a running Docker daemon (required for sandbox operations, not for building/testing)
- `Node.js 20+` (only if building `OpenClaw/web`)

### Run the sandbox server

```bash
dotnet run --project src/OpenSandbox.Server
```

Default dev URL (`launchSettings.json`): `http://localhost:5237`
- OpenAPI document: `http://localhost:5237/openapi/v1.json`
- Health check: `http://localhost:5237/health`

### Run OpenClaw (optional control plane)

```bash
cd OpenClaw/web && npm ci && npm run build && cd ../..
dotnet run --project OpenClaw/OpenSandbox.OpenClaw
```

Default dev URL (`launchSettings.json`): `http://localhost:5091` (Swagger UI at `/swagger`).

## Configuration

### `OpenSandbox`

| Key | Default | Description |
| --- | --- | --- |
| `Tokens` | `['dev-sandbox-key']` | Allowed API keys or bearer tokens (empty disables `/v1/*` auth) |
| `CleanupIntervalSeconds` | `30` | Interval for cleaning up expired sandboxes |
| `ProxyUpstreamHost` | `127.0.0.1` | Upstream host used by the server-side proxy |
| `EndpointHost` | `null` | Optional host override for returned endpoint URLs |
| `Proxy.ActivityTimeoutMinutes` | `10` | Activity timeout for proxied requests |
| `Proxy.SignedUrlLifetimeMinutes` | `10` | Expiration window for signed proxy URLs |
| `Proxy.SignedUrlSecret` | `null` | HMAC signing secret (falls back to the first configured token) |

### `DockerRuntime`

| Key | Default | Description |
| --- | --- | --- |
| `DockerCommand` | `docker` | Docker CLI command name or absolute path |
| `PublishedPorts` | `80, 443, 3000, 4173, 5000, 5050, 5173, 8000, 8080, 8081, 8787, 18789` | Ports pre-published to the host when creating containers |
| `InternalNetworkName` | `opensandbox-internal` | Shared Docker `--internal` network name for `Internal` network policy |

### `FileSystemStore`

| Key | Default | Description |
| --- | --- | --- |
| `StorePath` | `data/sandboxes.json` | Path of the sandbox metadata store file |

## Authentication

Requests under `/v1/*` accept:
- API Key header: `OPEN-SANDBOX-API-KEY` or `OPEN_SANDBOX_API_KEY`
- Bearer token header: `Authorization: Bearer <token>`
- HMAC-signed proxy URLs (`ose`/`oss` query parameters) for `/v1/sandboxes/{id}/proxy/{port}`

## API Examples

### Create a sandbox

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

### Get a proxied endpoint

```bash
curl "http://localhost:5237/v1/sandboxes/<id>/endpoints/80?useServerProxy=true" \
  -H "OPEN-SANDBOX-API-KEY: dev-sandbox-key"
```

### Execute a command

```bash
curl -X POST http://localhost:5237/v1/sandboxes/<id>/exec \
  -H "Content-Type: application/json" \
  -H "OPEN-SANDBOX-API-KEY: dev-sandbox-key" \
  -d '{ "command": "echo hello" }'
```

## .NET SDK Example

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

### DI registration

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

## Development

```bash
dotnet build OpenSandbox.slnx
dotnet test OpenSandbox.slnx
dotnet run --project samples/dotnet/OpenSandbox.Sample
```

Useful environment variables for the sample:
- `OPEN_SANDBOX_BASE_URL`
- `OPEN_SANDBOX_API_KEY`
- `OPEN_SANDBOX_BEARER_TOKEN`
- `OPEN_SANDBOX_SAMPLE_MODE`

## Star History

[![Star History Chart](https://api.star-history.com/svg?repos=AIDotNet/OpenSandbox&type=Date)](https://star-history.com/#AIDotNet/OpenSandbox&Date)

## License

See [LICENSE](./LICENSE).
