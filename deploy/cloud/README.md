# OpenSandbox Cloud Production Deployment & Operations Guide

This directory contains production node provisioning scripts, `nftables` egress isolation rules, container usage metering, and a multi-node Docker Compose stack with S3 hibernation (`Hibernate-to-S3`) for Octopus Cloud.

## Files

| File | Purpose |
|---|---|
| `setup-node.sh` | Idempotent Ubuntu/Debian worker node setup: gVisor (`runsc`), XFS `pquota` volume mount, `osb-cloud` bridge (`ICC=false`), `nftables` ruleset, and systemd usage collector timer. |
| `nftables-osb-cloud.nft` | Host & egress firewall blocking container access to RFC1918/CGNAT/loopback/cloud metadata (`169.254.169.254`, `100.100.100.200`) and outbound SMTP (`25/465/587`). |
| `usage-collector.sh` | Polls Docker Engine Unix socket for managed container RX/TX traffic, CPU seconds, and managed volume disk usage; POSTs positive deltas to `Octopus-Server` `/v1/internal/cloud/usage`. |
| `docker-compose.cloud.yml` | Multi-node evaluation / staging stack (`PostgreSQL 17` + `MinIO` S3 + 2x `OpenSandbox.Server` + `OpenSandbox.ControlPlane`). |
| `.env.cloud.example` | Configuration template (replace all secrets before production use). |

## 1. Provision Linux Worker Nodes

On each Linux compute node (Ubuntu 24.04 / Debian 12 with Docker Engine installed):

```bash
sudo \
  INSTALL_GVISOR=1 \
  XFS_DEVICE=/dev/nvme1n1 \
  VOLUME_ROOT=/var/lib/opensandbox/volumes \
  ALLOWED_INTERNAL_CIDRS=10.20.0.10/32 \
  OCTOPUS_SERVER_URL=https://octoterm.si \
  CLOUD_INTERNAL_TOKEN=<shared-internal-token> \
  NODE_ID=hk-free-01 \
  ./setup-node.sh
```

> **Note:** When running `OpenSandbox.Server` inside Docker, bind-mount the volume root at the **same path** on host and container (e.g. `/var/lib/opensandbox/volumes:/var/lib/opensandbox/volumes`) so Docker Engine bind-mount paths resolve identically.

## 2. Start Multi-Node Stack (Staging / Local Cluster)

```bash
cp .env.cloud.example .env
# Generate a 32-byte Base64 master key for per-volume AES-256-GCM encryption:
openssl rand -base64 32
mkdir -p /var/lib/opensandbox/volumes-node-1 /var/lib/opensandbox/volumes-node-2
docker compose -f docker-compose.cloud.yml --env-file .env up -d --build
```

## 3. Register Worker Nodes & Cloud Tenant

Register `free` pool nodes (and separate `paid` pool nodes on dedicated hosts in production):

```bash
CP=http://127.0.0.1:5290
ADMIN_KEY=osp_admin_change_me_key

curl -fsS -X POST "$CP/api/v1/nodes" \
  -H "OPEN-SANDBOX-API-KEY: $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{
    "name": "node-free-1",
    "baseUrl": "http://opensandbox-node-1:8080",
    "apiToken": "change_me_node1_key",
    "region": "hk",
    "labels": { "pool": "free", "runtime": "gvisor" },
    "capacityCpu": "16",
    "capacityMemory": "32Gi",
    "maxSandboxes": 20
  }'

curl -fsS -X POST "$CP/api/v1/nodes" \
  -H "OPEN-SANDBOX-API-KEY: $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{
    "name": "node-free-2",
    "baseUrl": "http://opensandbox-node-2:8080",
    "apiToken": "change_me_node2_key",
    "region": "hk",
    "labels": { "pool": "free", "runtime": "gvisor" },
    "capacityCpu": "16",
    "capacityMemory": "32Gi",
    "maxSandboxes": 20
  }'
```

Create the dedicated Octopus Cloud tenant and issue a `Developer` API key for `Octopus-Server`:

```bash
TENANT_ID=$(curl -fsS -X POST "$CP/api/v1/tenants" \
  -H "OPEN-SANDBOX-API-KEY: $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{
    "slug": "octopus-cloud",
    "name": "Octopus Cloud",
    "maxConcurrentSandboxes": 500,
    "maxTotalCpu": "1000",
    "maxTotalMemory": "2048Gi",
    "maxSandboxCpu": "8",
    "maxSandboxMemory": "16Gi",
    "allowNeverExpires": true
  }' | jq -r .id)

curl -fsS -X POST "$CP/api/v1/tenants/$TENANT_ID/api-keys" \
  -H "OPEN-SANDBOX-API-KEY: $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{ "name": "octopus-server", "role": "Developer" }'
```

Configure `Octopus-Server`:

```bash
Cloud__InternalToken=<shared-internal-token>
Cloud__ControlPlaneUrl=http://<controlplane-host>:5290
Cloud__ControlPlaneApiKey=<developer-api-key-above>
Cloud__DefaultImage=octopus-cloud-host:latest
Cloud__DefaultRuntime=runsc
Cloud__DefaultNetworkPolicy=Egress
```

## 4. Pool Hibernation & Disaster Recovery Policies

- **`free` pool**:
  - `stop` pushes an encrypted generation-fenced snapshot (`generations/{gen:D10}.tar.gz.enc` + `manifest.json`) to S3, releases `LeaseNodeId`, and frees node CPU/RAM.
  - `start` hot-starts on the original node when capacity is available; if the original node is full, cordoned, draining, or unhealthy, ControlPlane automatically schedules another `pool=free` node, pulls & decrypts the S3 snapshot, and recreates the container transparently.
- **`paid` pool**:
  - Original node unavailability returns `409 Conflict` (`NodeUnavailable`) by default to prevent silently overwriting newer local state with an older snapshot.
  - After operator/user confirmation, trigger recovery explicitly:
    ```bash
    curl -X POST "$CP/api/v1/instances/$INSTANCE_ID/start" \
      -H "OPEN-SANDBOX-API-KEY: $DEV_KEY" \
      -H "Content-Type: application/json" \
      -d '{"allowFallbackSnapshot": true}'
    ```
