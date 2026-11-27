# OpenSandbox Docker Compose Deployment

Production-ready reference stack combining:

- **`opensandbox-controlplane`** (`:5290`) — multi-tenant control plane, node scheduler, template registry, RBAC/quotas, and multi-node wildcard preview gateway.
- **`opensandbox-server`** (`:5237`) — Docker Engine API data-plane node with security hardening (`CapDrop: ALL`, `no-new-privileges`, `PidsLimit`, swap disabled).
- **`postgres`** — PostgreSQL 17 Alpine backing the ControlPlane database.
- **`prometheus`** (`:9090`) — metrics scraper for `/metrics` on both ControlPlane and DataPlane.

## 1. Configure and Start the Stack

From the repository root (or inside `deploy/`):

```bash
cd deploy
cp .env.example .env
# Edit .env to replace all dev secrets/passwords before exposing beyond localhost.

docker compose up -d --build
```

Verify both services are healthy:

```bash
curl -fsS http://localhost:5237/health && echo " (server ok)"
curl -fsS http://localhost:5290/health && echo " (controlplane ok)"
```

## 2. Register the Local Data-Plane Node

Register the `opensandbox-server` container as a scheduled node in `opensandbox-controlplane` using the bootstrap PlatformAdmin API key from `.env`:

```bash
source .env

NODE_ID=$(curl -fsS -X POST http://localhost:5290/api/v1/nodes \
  -H "Content-Type: application/json" \
  -H "OPEN-SANDBOX-API-KEY: ${CONTROLPLANE_BOOTSTRAP_ADMIN_KEY}" \
  -d "{
    \"name\": \"local-docker\",
    \"baseUrl\": \"http://opensandbox-server:8080\",
    \"apiToken\": \"${SANDBOX_NODE_API_KEY}\",
    \"region\": \"local\",
    \"zone\": \"local-a\",
    \"labels\": { \"env\": \"compose\", \"runtime\": \"docker\" },
    \"capacityCpu\": \"8\",
    \"capacityMemory\": \"16Gi\",
    \"maxSandboxes\": 50
  }" | python3 -c "import sys, json; print(json.load(sys.stdin)['id'])")

echo "Registered node: ${NODE_ID}"
```

Run an immediate health probe against the registered node:

```bash
curl -fsS -X POST "http://localhost:5290/api/v1/nodes/${NODE_ID}/health" \
  -H "OPEN-SANDBOX-API-KEY: ${CONTROLPLANE_BOOTSTRAP_ADMIN_KEY}"
```

You should see `"healthStatus": "Healthy"`.

## 3. Configure Wildcard Subdomain Previews (`*.sandbox.local`)

`opensandbox-controlplane` routes preview requests for `{port}-{slug}.{BaseDomain}` (e.g., `http://3000-my-app.sandbox.local/`) to the hosting data-plane node and automatically wakes idle-paused instances.

### Wildcard DNS

- **Production:** Add a wildcard DNS `A`/`AAAA` record `*.sandbox.example.com -> <reverse-proxy-ip>` and set `CONTROLPLANE_PREVIEW_BASE_DOMAIN=sandbox.example.com` and `CONTROLPLANE_PREVIEW_SCHEME=https` in `.env`.
- **Local dev (zero config):** Set `CONTROLPLANE_PREVIEW_BASE_DOMAIN=127.0.0.1.nip.io` in `.env` so any `*.127.0.0.1.nip.io` resolves to `127.0.0.1` automatically.
- **Local dev (`*.sandbox.local`):** Configure `dnsmasq` with `address=/.sandbox.local/127.0.0.1` (macOS: `/etc/resolver/sandbox.local` pointing to `127.0.0.1`).

### Caddy Reverse Proxy Example

```caddyfile
*.sandbox.local, sandbox.local {
    reverse_proxy 127.0.0.1:5290 {
        header_up Host {host}
        header_up X-Real-IP {remote_host}
        header_up X-Forwarded-Proto {scheme}
        flush_interval -1
    }
}
```

> For production wildcard TLS (`*.sandbox.example.com`), use a Caddy DNS-01 challenge plugin (e.g., Cloudflare, Route53) and set `CONTROLPLANE_PREVIEW_SCHEME=https`.

### Nginx Reverse Proxy Example

```nginx
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    listen 80;
    server_name sandbox.local *.sandbox.local;

    location / {
        proxy_pass http://127.0.0.1:5290;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_buffering off;
        proxy_read_timeout 3600s;
    }
}
```

## 4. Inspect Metrics in Prometheus

Open [http://localhost:9090](http://localhost:9090):

- **Scrape health:** Navigate to **Status → Targets** to confirm both `opensandbox-controlplane` (`opensandbox-controlplane:8080/metrics`) and `opensandbox-server` (`opensandbox-server:8080/metrics`) report state **UP**.
- **Query metrics:** Open **Graph** and query `opensandbox_` metrics directly.

## 5. Production Notes

- **Secrets:** Rotate `POSTGRES_PASSWORD`, `SANDBOX_NODE_API_KEY`, `SANDBOX_PROXY_SIGNING_SECRET`, `CONTROLPLANE_BOOTSTRAP_ADMIN_KEY`, and `CONTROLPLANE_PREVIEW_SIGNING_SECRET` before deployment.
- **DataProtection keys:** The `controlplane-keys` volume (`/app/data/keys`) encrypts registered node API tokens stored in PostgreSQL; back it up alongside PostgreSQL so encrypted node tokens remain readable across upgrades.
- **Data-plane isolation:** In multi-node production deployments, run `opensandbox-server` on dedicated worker hosts (not co-located with the control plane or database) and restrict Docker socket access.
- **Tear down:** Run `docker compose down` to stop containers while preserving volumes, or `docker compose down -v` to remove volumes as well.
