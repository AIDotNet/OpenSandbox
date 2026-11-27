# AGENTS.md

OpenSandbox is a .NET sandbox-manager data-plane service (ASP.NET Core + native Docker Engine API) with a multi-target .NET SDK and sample app.

## Layout

- `src/OpenSandbox.Abstractions` — core models, typed domain exceptions, and `ISandboxRuntime` / `ISandboxStore`; keep it dependency-free.
- `src/OpenSandbox.Contracts` — shared HTTP API DTOs (`OpenSandbox.Contracts` namespace); keep it dependency-free.
- `src/OpenSandbox.Runtime.Docker` — native Docker Engine REST API runtime (Unix socket / Named pipe / TCP, hijacked HTTP Upgrade PTY + resize, TAR archive file I/O, security hardening, host volume allowlist, dynamic container-IP port resolution, Docker Events streaming). No `docker` CLI dependency.
- `src/OpenSandbox.Store.FileSystem` — cached, atomic single-JSON-file sandbox store.
- `src/OpenSandbox.Server` — minimal-API HTTP/WebSocket data-plane server; DI lives in `Extensions/`, middleware in `Middleware/`, proxy in `Proxy/`, and routes in `Endpoints/`.
- `src/OpenSandbox.ControlPlane` — multi-tenant, multi-node platform control plane (ASP.NET Core + EF Core SQLite/PostgreSQL + OIDC/JWT Bearer + DataProtection + YARP multi-node subdomain preview gateway): node registry & two-phase scheduler (`LeastAllocated` / `BinPacking` + `NodeSelector`), generic parameterized template registry with remote file injection, template warm pools (`WarmPoolService`), container snapshots, tenant quotas, idle auto-pause & preview auto-wake, scoped RBAC API keys (`PlatformAdmin` / `TenantAdmin` / `Developer` / `Viewer`), audit logs, Prometheus `/metrics`, and SPA static hosting (`web/dist` / `wwwroot`).
- `web` — React 19 + TypeScript + Vite + Tailwind CSS v4 management console SPA for `OpenSandbox.ControlPlane`.
- `deploy` — Docker Compose production/dev stack (`OpenSandbox.ControlPlane` + `OpenSandbox.Server` + PostgreSQL 17 + Prometheus).
- `sdks/dotnet/OpenSandbox.Sdk` — multi-target SDK (`netstandard2.1;net8.0;net10.0;net11.0`); keep it netstandard2.1-compatible.
- `samples/dotnet/OpenSandbox.Sample` — runnable SDK sample (requires a live server and Docker daemon).
- `tests/OpenSandbox.Sdk.Tests` — xUnit SDK tests stubbing HTTP with `TestServer` (no Docker required).
- `tests/OpenSandbox.Server.Tests` — xUnit runtime, store, proxy, subdomain, auth, and service tests (no Docker required).
- `tests/OpenSandbox.ControlPlane.Tests` — xUnit multi-node scheduler, template renderer, RBAC/quota, audit log, and multi-node subdomain preview gateway tests (in-memory SQLite + `TestServer`, no Docker required).
- `docs/ARCHITECTURE.md` — architecture overview, dependency matrix, and runtime/security model.
- `docs/PLATFORM_DESIGN.md` — target control-plane design for internal hosted app/workspace platform (multi-node scheduling, generic templates, subdomain preview, multi-tenant governance).

## Toolchain

- Use the .NET 11 SDK pinned by `global.json` (`11.0.100`, `rollForward: latestFeature`). Projects multi-target `net10.0;net11.0` (SDK also targets `netstandard2.1;net8.0`). Do not downgrade TFMs.
- `Directory.Build.props` enables nullable, implicit usings, latest LangVersion, deterministic builds, .NET analyzers (`latest-recommended`), and NuGet auditing for every project.
- NuGet package versions are managed centrally in `Directory.Packages.props`; do not specify `Version` on `<PackageReference>` items in `.csproj` files.
- Coding style and line endings are configured via `.editorconfig` and `.gitattributes`.
- A running Docker daemon is required for live sandbox operations, not for building or tests.

## Commands

```bash
dotnet build OpenSandbox.slnx                              # whole solution
dotnet test OpenSandbox.slnx                               # SDK + Server unit tests (fast, Docker-free)
dotnet run --project src/OpenSandbox.Server -f net11.0     # http://localhost:5237 (or -f net10.0)
```

- The server's dev URL is `http://localhost:5237`. Its OpenAPI document is at `/openapi/v1.json`; there is no Swagger UI on the sandbox server.
- Health is `GET /health` (anonymous). Everything under `/v1/*` requires `OPEN-SANDBOX-API-KEY` / `OPEN_SANDBOX_API_KEY` or `Authorization: Bearer` (constant-time verified against `OpenSandbox:Tokens`), or a valid HMAC-signed proxy URL/cookie. If `Tokens` is empty, `/v1/*` authentication is disabled.
- Use `dotnet run --project ...` for normal development so `launchSettings.json` supplies environment variables.

### Docker

- `dotnet publish src/OpenSandbox.Server/OpenSandbox.Server.csproj -f net11.0` (or `-f net10.0`) publishes cleanly.
- `src/OpenSandbox.Server/Dockerfile` builds with the .NET 11 SDK and supports `ARG DOTNET_VERSION=11.0` (override with `--build-arg DOTNET_VERSION=10.0` for .NET 10 runtime images), listening on `http://+:8080`. Because `OpenSandbox.Runtime.Docker` talks directly to the Docker Engine API over `/var/run/docker.sock`, no `docker` CLI binary is required inside the container image.

## Behavior and data

- Sandboxes are created via Docker Engine API with label `opensandbox.managed=true` and default security hardening (`CapDrop: ALL`, `no-new-privileges`, `PidsLimit`, `DisableSwap`).
- Host bind mounts are denied unless `DockerRuntime:AllowedHostVolumeRoots` is configured (or `AllowUnrestrictedHostVolumes` is explicitly enabled).
- `networkPolicy.defaultAction` accepts `Allow`, `Deny`, or `Internal` (case-insensitive); unknown values return `400 Bad Request`.
- Proxy URLs support both path-prefix (`/v1/sandboxes/{id}/proxy/{port}/...`) and wildcard subdomain preview (`{port}-{id}.{SubdomainBaseDomain}` when `OpenSandbox:Proxy:SubdomainBaseDomain` is configured), authorized via HMAC-signed URLs (`ose`/`oss`) with sliding-window cookies.
- Store path is resolved relative to the app's content root and persisted atomically (`temp` + `File.Move`). Do not overwrite or delete committed `src/OpenSandbox.Server/data/sandboxes.json` unless explicitly asked.
- Terminal WebSocket clients send JSON `{"type":"input","data":"..."}` or `{"type":"resize","cols":N,"rows":N}` (applied via Docker Engine `POST /exec/{id}/resize` across Linux/macOS/Windows); any other text is written to the PTY. Logs WebSocket is read-only.

## Conventions

- Keep `Program.cs` focused on app wiring; put DI registrations in `Extensions/`, middleware in `Middleware/`, proxy logic in `Proxy/`, and Minimal API routes in `Endpoints/`.
- Share HTTP API DTOs via `src/OpenSandbox.Contracts`.
- Options classes expose `const string SectionName` and bind from configuration. Serialization uses web defaults (camelCase).
- Throw typed `SandboxException` subclasses from `OpenSandbox.Abstractions` for domain/validation errors so `GlobalExceptionHandlingMiddleware` returns structured HTTP status codes.
