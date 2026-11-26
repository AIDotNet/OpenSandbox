# AGENTS.md

OpenSandbox is a .NET sandbox-manager service (ASP.NET Core + local Docker CLI) with a .NET SDK,
sample apps, and `OpenClaw`, a control-plane web app plus React/Vite console.

## Layout

- `src/OpenSandbox.Abstractions` — core models and `ISandboxRuntime` / `ISandboxStore`; keep it dependency-free.
- `src/OpenSandbox.Contracts` — shared HTTP API DTOs (`OpenSandbox.Contracts` namespace) reused by `OpenSandbox.Server` and `OpenSandbox.OpenClaw`; keep it dependency-free.
- `src/OpenSandbox.Runtime.Docker` — runtime that shells out to the `docker` CLI (not the Engine API).
- `src/OpenSandbox.Store.FileSystem` — single-JSON-file sandbox store.
- `src/OpenSandbox.Server` — minimal-API HTTP/WebSocket server; DI lives in `Extensions/`, auth middleware in `Middleware/`, and routes in `Endpoints/`.
- `sdks/dotnet/OpenSandbox.Sdk` — multi-target SDK (`netstandard2.1;net8.0;net10.0`); keep it netstandard2.1-compatible.
- `samples/dotnet/*` — runnable SDK samples (require a live server and Docker).
- `tests/OpenSandbox.Sdk.Tests` — xUnit tests; they stub HTTP with `TestServer` and need no Docker.
- `OpenClaw/OpenSandbox.OpenClaw` — ASP.NET Core app (SQLite + EF Core `EnsureCreated`, cookie auth, Swagger UI); DI lives in `Extensions/` and routes in `Endpoints/`.
- `OpenClaw/web` — React 19 + Vite + Tailwind + shadcn/ui console; `npm run build` output is served by the OpenClaw app.
- `OpenClaw/docker-compose.yml` — container deployment for the OpenClaw app.
- `docs/ARCHITECTURE.md` — architecture overview, dependency matrix, and runtime/security model.

## Toolchain

- Use the .NET 10 SDK pinned by `global.json` (`10.0.301`, `rollForward: latestFeature`). Projects target `net10.0`. Do not downgrade TFMs.
- `Directory.Build.props` enables nullable, implicit usings, latest LangVersion, deterministic builds, .NET analyzers (`latest-recommended`), and NuGet auditing for every project.
- NuGet package versions are managed centrally in `Directory.Packages.props`; do not specify `Version` on `<PackageReference>` items in `.csproj` files.
- Coding style and line endings are configured via `.editorconfig` and `.gitattributes`.
- The Docker CLI and a running Docker daemon are required for sandbox operations, not for building or tests.

## Commands

```bash
dotnet build OpenSandbox.slnx          # whole solution
dotnet test OpenSandbox.slnx           # SDK tests only (fast, Docker-free)
dotnet run --project src/OpenSandbox.Server        # http://localhost:5237 (launchSettings)
dotnet run --project OpenClaw/OpenSandbox.OpenClaw # http://localhost:5091, Swagger at /swagger
```

- The server's dev URL is `http://localhost:5237`. Its OpenAPI document is at `/openapi/v1.json`; there is no Swagger UI on the sandbox server.
- Health is `GET /health` (anonymous). Everything under `/v1/*` requires `OPEN-SANDBOX-API-KEY` /
  `OPEN_SANDBOX_API_KEY` or `Authorization: Bearer`, validated against `OpenSandbox:Tokens`.
  If `Tokens` is empty, `/v1/*` authentication is disabled.
- Use `dotnet run --project ...` for normal development so `launchSettings.json` supplies environment variables.

### Web console

```bash
cd OpenClaw/web
npm ci                               # package-lock.json is committed alongside bun.lock
npm run dev                          # proxies /api to http://localhost:5091
npm run build                        # required before the OpenClaw app can serve the UI
npm run typecheck
npm run lint
```

- `OPENCLAW_API_PROXY_TARGET` overrides the Vite proxy target.
- The OpenClaw app serves `OpenClaw/web/dist` only if that directory exists at startup; build the web app first.
- `npm run lint` currently fails on existing code (React hooks rules). Do not "fix" unrelated lint errors;
  ensure your own changes add no new ones.
- Prettier: no semicolons, double quotes, 2 spaces, 80-column width, Tailwind class sorting.
  Run `npm run format` in `OpenClaw/web`.
- `src/components/ui` holds generated shadcn components; prefer composing them over rewriting them.

### Docker

- Both `dotnet publish src/OpenSandbox.Server/OpenSandbox.Server.csproj` and
  `dotnet publish OpenClaw/OpenSandbox.OpenClaw/OpenSandbox.OpenClaw.csproj` publish cleanly with no duplicate `appsettings*.json` conflicts because OpenClaw references `OpenSandbox.Contracts` instead of `OpenSandbox.Server`.
- Both Dockerfiles use .NET 10 base images and listen on `http://+:8080`. Compose maps `8088:8080`.

## Behavior and data

- Sandboxes run through `docker run` with label `opensandbox.managed=true`; ports are published only from
  the `DockerRuntime:PublishedPorts` allowlist. `networkPolicy.defaultAction` accepts `Allow`, `Deny`, or
  `Internal` (case-insensitive); unknown values throw.
- Proxy URLs under `/v1/sandboxes/{id}/proxy/{port}` are HMAC-signed (`ose`/`oss` query params) with
  `OpenSandbox:Proxy:SignedUrlSecret`, falling back to the first configured token.
- Store path and OpenClaw DB path are resolved relative to each app's content root. Runtime state is
  committed in the repo: `src/OpenSandbox.Server/data/sandboxes.json`,
  `OpenClaw/OpenSandbox.OpenClaw/Data/openclaw.db*`, and `Data/keys/`. Do not overwrite or delete these
  unless the task is explicitly about resetting local state.
- OpenClaw initializes its schema with `EnsureCreated`, not migrations. After model changes, delete the
  local SQLite DB to recreate it; there is no migration to add.
- OpenClaw bootstraps an admin only when no admin user exists. Dev credentials come from
  `launchSettings.json` (`admin` / `admin123456`); the committed DB already contains an admin.
- Terminal WebSocket clients send JSON `{"type":"input","data":"..."}` or
  `{"type":"resize","cols":N,"rows":N}`; any other text is written to the shell. Logs WebSocket is read-only.

## Conventions

- Keep `Program.cs` focused on app wiring; put DI registrations in `Extensions/`, middleware in `Middleware/`, and Minimal API routes in `Endpoints/`.
- Share HTTP API DTOs via `src/OpenSandbox.Contracts` instead of duplicating DTOs or referencing Web host projects.
- Options classes expose `const string SectionName` and bind from configuration. Serialization uses web defaults (camelCase).
- User-facing console copy and several API error messages are Chinese; keep new copy consistent.
- Don't commit generated state or machine-specific paths; keep new paths relative to the content root.
