#!/usr/bin/env bash
# =============================================================================
# OpenSandbox Cloud Worker Node Provisioning Script (Ubuntu 24.04 / Debian 12)
# =============================================================================
# Configures a Linux compute node for Octopus Cloud / OpenSandbox:
#   1. Verifies Docker Engine and optionally installs gVisor (`runsc`).
#   2. Prepares the managed volume root (with optional XFS `pquota` mount).
#   3. Creates the isolated egress bridge network `osb-cloud` (`br-osb-cloud`,
#      ICC disabled) and loads `nftables` egress isolation rules.
#   4. Optionally installs the systemd timer for `usage-collector.sh`.
#
# Environment variables (all optional):
#   INSTALL_GVISOR=1               Install and register gVisor `runsc` runtime (default: 1)
#   VOLUME_ROOT=/var/lib/opensandbox/volumes
#   XFS_DEVICE=                    Dedicated block device (e.g. /dev/nvme1n1) to format & mount XFS+pquota
#   OSB_SUBNET=172.30.0.0/16       Subnet for `osb-cloud` Docker bridge
#   ALLOWED_INTERNAL_CIDRS=        Comma-separated private IPv4 CIDRs reachable from sandboxes (e.g. 10.20.0.10/32)
#   OCTOPUS_SERVER_URL=            If set with CLOUD_INTERNAL_TOKEN, installs usage collector timer
#   CLOUD_INTERNAL_TOKEN=          Bearer token matching Octopus-Server Cloud__InternalToken
#   NODE_ID=                       Node identifier reported in usage samples (default: hostname)
# =============================================================================

set -euo pipefail

if [[ "${EUID}" -ne 0 ]]; then
  echo "error: run setup-node.sh as root (sudo)." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INSTALL_GVISOR="${INSTALL_GVISOR:-1}"
VOLUME_ROOT="${VOLUME_ROOT:-/var/lib/opensandbox/volumes}"
XFS_DEVICE="${XFS_DEVICE:-}"
OSB_SUBNET="${OSB_SUBNET:-172.30.0.0/16}"
ALLOWED_INTERNAL_CIDRS="${ALLOWED_INTERNAL_CIDRS:-}"
NODE_ID="${NODE_ID:-$(hostname -s)}"

log() { echo "[setup-node] $*"; }

log "1/5 Installing base packages (xfsprogs, nftables, jq, curl, ca-certificates)..."
apt-get update -qq
apt-get install -y -qq xfsprogs nftables jq curl ca-certificates gnupg redsocks >/dev/null

if ! command -v docker >/dev/null 2>&1; then
  log "Docker not found; please install docker-ce before running setup-node.sh." >&2
  exit 1
fi

if [[ "${INSTALL_GVISOR}" == "1" ]]; then
  if ! command -v runsc >/dev/null 2>&1; then
    log "2/5 Installing gVisor (runsc)..."
    curl -fsSL https://gvisor.dev/archive.key | gpg --dearmor -o /usr/share/keyrings/gvisor-archive-keyring.gpg
    echo "deb [arch=$(dpkg --print-architecture) signed-by=/usr/share/keyrings/gvisor-archive-keyring.gpg] https://storage.googleapis.com/gvisor/releases release main" \
      > /etc/apt/sources.list.d/gvisor.list
    apt-get update -qq
    apt-get install -y -qq runsc >/dev/null
  else
    log "2/5 gVisor (runsc) already installed: $(runsc --version | head -n 1)"
  fi

  log "Registering runsc runtime in Docker daemon..."
  runsc install -- --platform=systrap
  systemctl reload docker || systemctl restart docker
else
  log "2/5 Skipping gVisor installation (INSTALL_GVISOR=${INSTALL_GVISOR})."
fi

log "3/5 Preparing managed volume root at ${VOLUME_ROOT}..."
mkdir -p "${VOLUME_ROOT}"
if [[ -n "${XFS_DEVICE}" ]]; then
  if ! mountpoint -q "${VOLUME_ROOT}"; then
    if ! blkid "${XFS_DEVICE}" >/dev/null 2>&1; then
      log "Formatting ${XFS_DEVICE} as XFS..."
      mkfs.xfs -f "${XFS_DEVICE}"
    fi
    UUID="$(blkid -s UUID -o value "${XFS_DEVICE}")"
    if ! grep -q "${VOLUME_ROOT}" /etc/fstab; then
      echo "UUID=${UUID} ${VOLUME_ROOT} xfs defaults,noatime,pquota 0 2" >> /etc/fstab
    fi
    mount -o defaults,noatime,pquota "${VOLUME_ROOT}"
  fi
  xfs_quota -x -c "state" "${VOLUME_ROOT}" || true
else
  log "No XFS_DEVICE provided; using existing filesystem at ${VOLUME_ROOT}."
  if df -T "${VOLUME_ROOT}" | awk 'NR==2 {print $2}' | grep -qx "xfs"; then
    log "Filesystem at ${VOLUME_ROOT} is XFS; verify 'prjquota' is enabled in mount options."
  else
    log "WARNING: ${VOLUME_ROOT} is not XFS. Set DockerRuntime__Volumes__RequireXfsQuota=false or mount an XFS+pquota disk."
  fi
fi

log "4/5 Creating Docker bridge network 'osb-cloud' (br-osb-cloud, ICC disabled)..."
if ! docker network inspect osb-cloud >/dev/null 2>&1; then
  docker network create \
    --driver bridge \
    --subnet "${OSB_SUBNET}" \
    --opt com.docker.network.bridge.name=br-osb-cloud \
    --opt com.docker.network.bridge.enable_icc=false \
    osb-cloud >/dev/null
fi

mkdir -p /etc/nftables.d
install -m 0644 "${SCRIPT_DIR}/nftables-osb-cloud.nft" /etc/nftables.d/opensandbox-cloud.nft
install -m 0755 "${SCRIPT_DIR}/osb-egress" /usr/local/bin/osb-egress
install -m 0755 "${SCRIPT_DIR}/osb-resi-redir.py" /usr/local/bin/osb-resi-redir.py
mkdir -p /etc/opensandbox/egress
touch /etc/opensandbox/egress-exemptions
nft -f /etc/nftables.d/opensandbox-cloud.nft

if [[ -n "${ALLOWED_INTERNAL_CIDRS}" ]]; then
  IFS=',' read -ra CIDRS <<< "${ALLOWED_INTERNAL_CIDRS}"
  for cidr in "${CIDRS[@]}"; do
    trimmed="$(echo "${cidr}" | xargs)"
    if [[ -n "${trimmed}" ]]; then
      nft add element inet opensandbox_cloud allowed_internal_v4 "{ ${trimmed} }"
      log "Allowlisted internal destination ${trimmed} in opensandbox_cloud nftables set."
    fi
  done
fi

if [[ -f /etc/nftables.conf ]] && ! grep -q '/etc/nftables.d/opensandbox-cloud.nft' /etc/nftables.conf; then
  echo 'include "/etc/nftables.d/opensandbox-cloud.nft"' >> /etc/nftables.conf
fi
systemctl enable nftables >/dev/null 2>&1 || true

log "5/5 Configuring usage collector..."
install -m 0755 "${SCRIPT_DIR}/usage-collector.sh" /usr/local/bin/opensandbox-usage-collector.sh
install -m 0755 "${SCRIPT_DIR}/osb-egress-agent" /usr/local/bin/osb-egress-agent
if [[ -n "${OCTOPUS_SERVER_URL:-}" && -n "${CLOUD_INTERNAL_TOKEN:-}" ]]; then
  cat >/etc/opensandbox-usage-collector.env <<EOF
OCTOPUS_SERVER_URL=${OCTOPUS_SERVER_URL}
CLOUD_INTERNAL_TOKEN=${CLOUD_INTERNAL_TOKEN}
NODE_ID=${NODE_ID}
VOLUME_ROOT=${VOLUME_ROOT}
EOF
  chmod 0600 /etc/opensandbox-usage-collector.env

  cat >/etc/systemd/system/opensandbox-usage-collector.service <<'EOF'
[Unit]
Description=OpenSandbox Cloud Usage Metering Collector
After=docker.service

[Service]
Type=oneshot
EnvironmentFile=/etc/opensandbox-usage-collector.env
ExecStart=/usr/local/bin/opensandbox-usage-collector.sh
EOF

  cat >/etc/systemd/system/opensandbox-usage-collector.timer <<'EOF'
[Unit]
Description=Run OpenSandbox Cloud Usage Collector every 60 seconds

[Timer]
OnBootSec=30s
OnUnitActiveSec=60s
AccuracySec=5s

[Install]
WantedBy=timers.target
EOF

  systemctl daemon-reload
  cat >/etc/systemd/system/osb-egress-agent.service <<'EOF'
[Unit]
Description=OpenSandbox residential egress reconciler
After=docker.service network-online.target

[Service]
Type=oneshot
KillMode=process
EnvironmentFile=/etc/opensandbox-usage-collector.env
ExecStart=/usr/local/bin/osb-egress-agent
EOF

  cat >/etc/systemd/system/osb-egress-agent.timer <<'EOF'
[Unit]
Description=Reconcile residential egress redirects every 45s

[Timer]
OnBootSec=20s
OnUnitActiveSec=45s
AccuracySec=5s

[Install]
WantedBy=timers.target
EOF

  systemctl daemon-reload
  systemctl enable --now osb-egress-agent.timer
  log "Enabled osb-egress-agent.timer (45s interval)."
  systemctl enable --now opensandbox-usage-collector.timer
  log "Enabled opensandbox-usage-collector.timer (60s interval)."
else
  log "Skipping systemd usage collector timer (set OCTOPUS_SERVER_URL and CLOUD_INTERNAL_TOKEN to enable)."
fi

log "Node provisioning complete."
