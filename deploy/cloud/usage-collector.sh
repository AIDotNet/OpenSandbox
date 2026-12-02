#!/usr/bin/env bash
# =============================================================================
# OpenSandbox Cloud Usage Collector (Docker Engine Unix Socket -> Octopus-Server)
# =============================================================================
# Samples running managed containers (`opensandbox.managed=true`), computes
# positive traffic (RX/TX) and CPU-second deltas since the previous tick plus
# current managed volume disk usage, and pushes a batch to:
#   POST ${OCTOPUS_SERVER_URL}/v1/internal/cloud/usage
#
# Required env:
#   OCTOPUS_SERVER_URL     e.g. https://octoterm.si or http://10.20.0.10:5080
#   CLOUD_INTERNAL_TOKEN   Shared bearer token matching Cloud__InternalToken
# Optional env:
#   NODE_ID                Node name/ID (default: hostname -s)
#   DOCKER_SOCKET          Default: /var/run/docker.sock
#   VOLUME_ROOT            Default: /var/lib/opensandbox/volumes
#   STATE_FILE             Default: /var/lib/opensandbox/usage-state.json
# =============================================================================

set -euo pipefail

: "${OCTOPUS_SERVER_URL:?OCTOPUS_SERVER_URL is required}"
: "${CLOUD_INTERNAL_TOKEN:?CLOUD_INTERNAL_TOKEN is required}"

NODE_ID="${NODE_ID:-$(hostname -s)}"
DOCKER_SOCKET="${DOCKER_SOCKET:-/var/run/docker.sock}"
VOLUME_ROOT="${VOLUME_ROOT:-/var/lib/opensandbox/volumes}"
STATE_FILE="${STATE_FILE:-/var/lib/opensandbox/usage-state.json}"

mkdir -p "$(dirname "${STATE_FILE}")"
if [[ ! -f "${STATE_FILE}" ]]; then
  echo '{"seq":0,"containers":{}}' > "${STATE_FILE}"
fi

docker_api() {
  curl -fsS --unix-socket "${DOCKER_SOCKET}" "http://localhost/v1.44$1"
}

PREV_STATE="$(cat "${STATE_FILE}")"
NEXT_SEQ="$(( $(echo "${PREV_STATE}" | jq -r '.seq // 0') + 1 ))"

CONTAINERS_JSON="$(docker_api '/containers/json?filters=%7B%22label%22%3A%5B%22opensandbox.managed%3Dtrue%22%5D%7D')"
CONTAINER_IDS="$(echo "${CONTAINERS_JSON}" | jq -r '.[].Id')"

ITEMS_JSON='[]'
NEW_CONTAINERS_STATE='{}'

# Per-container residential egress byte counters are written by each osb-resi-redir
# process to <state-dir>/<sanitized-container-name>.bytes (cumulative since redirector
# start; NAT-rule counters were dropped because netfilter only traverses NAT chains for
# the first packet of a connection, which undercounts massively).
EGRESS_STATE_DIR="${EGRESS_STATE_DIR:-/etc/opensandbox/egress}"

# Snapshot XFS project quota usage once per tick (O(1) filesystem metadata lookup instead of scanning files).
# Output map: project_id -> used_bytes (xfs_quota reports 1 KiB blocks).
declare -A XFS_USED_BY_PRJ=()
if command -v xfs_quota >/dev/null 2>&1 && [[ -d "${VOLUME_ROOT}" ]]; then
  while read -r prj_id used_kb _rest; do
    if [[ "${prj_id}" =~ ^#?[0-9]+$ && "${used_kb}" =~ ^[0-9]+$ ]]; then
      prj_num="${prj_id#\#}"
      XFS_USED_BY_PRJ["${prj_num}"]="$(( used_kb * 1024 ))"
    fi
  done < <(xfs_quota -x -c 'report -pbN' "${VOLUME_ROOT}" 2>/dev/null || true)
fi

for cid in ${CONTAINER_IDS}; do
  INSPECT="$(docker_api "/containers/${cid}/json" 2>/dev/null || true)"
  [[ -z "${INSPECT}" ]] && continue

  MACHINE_ID="$(echo "${INSPECT}" | jq -r '(.Config.Env // [])[] | select(startswith("OCTOPUS_MACHINE_ID=")) | sub("^OCTOPUS_MACHINE_ID=";"")' | head -n 1)"
  STORAGE_ID="$(echo "${INSPECT}" | jq -r '.Config.Labels["opensandbox.meta.storageId"] // ((.Config.Env // [])[] | select(startswith("OCTOPUS_STORAGE_ID=")) | sub("^OCTOPUS_STORAGE_ID=";"")) // ""' | head -n 1)"
  SANDBOX_ID="$(echo "${INSPECT}" | jq -r '.Config.Labels["opensandbox.id"] // ""')"
  [[ -z "${MACHINE_ID}" && -z "${SANDBOX_ID}" ]] && continue

  VOLUME_NAME="$(echo "${INSPECT}" | jq -r '.Config.Labels["opensandbox.meta.volumeName"] // ""')"
  if [[ -z "${VOLUME_NAME}" ]]; then
    MOUNT_SRC="$(echo "${INSPECT}" | jq -r --arg root "${VOLUME_ROOT%/}/" '(.Mounts // [])[] | select(.Type == "bind" and (.Source | startswith($root))) | .Source' | head -n 1)"
    if [[ -n "${MOUNT_SRC}" ]]; then
      REL_MOUNT="${MOUNT_SRC#"${VOLUME_ROOT%/}/"}"
      VOLUME_NAME="${REL_MOUNT%%/*}"
    fi
  fi
  if [[ -z "${VOLUME_NAME}" && -n "${MACHINE_ID}" ]]; then
    VOLUME_NAME="octo-home-${MACHINE_ID}"
  fi

  STATS="$(docker_api "/containers/${cid}/stats?stream=false&one-shot=true" 2>/dev/null || true)"
  [[ -z "${STATS}" ]] && continue

  RX_TOTAL="$(echo "${STATS}" | jq -r '[(.networks // {})[] | .rx_bytes // 0] | add // 0')"
  TX_TOTAL="$(echo "${STATS}" | jq -r '[(.networks // {})[] | .tx_bytes // 0] | add // 0')"
  CPU_NS="$(echo "${STATS}" | jq -r '.cpu_stats.cpu_usage.total_usage // 0')"
  CPU_SEC="$(( CPU_NS / 1000000000 ))"

  PREV_RX="$(echo "${PREV_STATE}" | jq -r --arg id "${cid}" '.containers[$id].rx // 0')"
  PREV_TX="$(echo "${PREV_STATE}" | jq -r --arg id "${cid}" '.containers[$id].tx // 0')"
  PREV_CPU="$(echo "${PREV_STATE}" | jq -r --arg id "${cid}" '.containers[$id].cpu // 0')"

  # Handle container counter resets cleanly
  RX_DELTA="$(( RX_TOTAL >= PREV_RX ? RX_TOTAL - PREV_RX : RX_TOTAL ))"
  TX_DELTA="$(( TX_TOTAL >= PREV_TX ? TX_TOTAL - PREV_TX : TX_TOTAL ))"
  CPU_DELTA="$(( CPU_SEC >= PREV_CPU ? CPU_SEC - PREV_CPU : CPU_SEC ))"

  CTR_NAME="$(echo "${INSPECT}" | jq -r '.Name // ""' | sed 's#^/##')"
  SANITIZED="$(echo -n "${CTR_NAME}" | tr -cd 'a-zA-Z0-9_-' | head -c 40)"
  RESI_TOTAL=0
  if [[ -f "${EGRESS_STATE_DIR}/${SANITIZED}.bytes" ]]; then
    RESI_TOTAL="$(cat "${EGRESS_STATE_DIR}/${SANITIZED}.bytes" 2>/dev/null || echo 0)"
    [[ "${RESI_TOTAL}" =~ ^[0-9]+$ ]] || RESI_TOTAL=0
  fi
  PREV_RESI="$(echo "${PREV_STATE}" | jq -r --arg id "${cid}" '.containers[$id].resi // 0')"
  RESI_DELTA="$(( RESI_TOTAL >= PREV_RESI ? RESI_TOTAL - PREV_RESI : RESI_TOTAL ))"

  DISK_BYTES=0
  if [[ -n "${VOLUME_NAME}" && -d "${VOLUME_ROOT}/${VOLUME_NAME}/data" ]]; then
    META_FILE="${VOLUME_ROOT}/${VOLUME_NAME}/.opensandbox-volume.json"
    PRJ_ID=""
    if [[ -f "${META_FILE}" ]]; then
      PRJ_ID="$(jq -r '.xfsProjectId // ""' "${META_FILE}" 2>/dev/null || true)"
    fi
    if [[ -n "${PRJ_ID}" && -n "${XFS_USED_BY_PRJ[${PRJ_ID}]+x}" ]]; then
      DISK_BYTES="${XFS_USED_BY_PRJ[${PRJ_ID}]}"
    else
      DISK_BYTES="$(du -sb "${VOLUME_ROOT}/${VOLUME_NAME}/data" 2>/dev/null | awk '{print $1}' || echo 0)"
    fi
  fi

  NEW_CONTAINERS_STATE="$(echo "${NEW_CONTAINERS_STATE}" | jq \
    --arg id "${cid}" \
    --argjson rx "${RX_TOTAL}" \
    --argjson tx "${TX_TOTAL}" \
    --argjson cpu "${CPU_SEC}" \
    --argjson resi "${RESI_TOTAL}" \
    '.[$id] = {rx: $rx, tx: $tx, cpu: $cpu, resi: $resi}')"

  ITEMS_JSON="$(echo "${ITEMS_JSON}" | jq \
    --arg machineId "${MACHINE_ID}" \
    --arg sandboxId "${SANDBOX_ID}" \
    --arg storageId "${STORAGE_ID}" \
    --arg volumeName "${VOLUME_NAME}" \
    --arg nodeId "${NODE_ID}" \
    --argjson seq "${NEXT_SEQ}" \
    --argjson rxDelta "${RX_DELTA}" \
    --argjson txDelta "${TX_DELTA}" \
    --argjson cpuDelta "${CPU_DELTA}" \
    --argjson diskBytes "${DISK_BYTES}" \
    --argjson resiDelta "${RESI_DELTA}" \
    '. + [{
      machineId: (if $machineId == "" then null else $machineId end),
      sandboxId: (if $sandboxId == "" then null else $sandboxId end),
      storageId: (if $storageId == "" then null else $storageId end),
      volumeName: (if $volumeName == "" then null else $volumeName end),
      nodeId: $nodeId,
      seq: $seq,
      rxBytesDelta: $rxDelta,
      txBytesDelta: $txDelta,
      cpuSecondsDelta: $cpuDelta,
      diskUsedBytes: $diskBytes,
      residentialBytesDelta: $resiDelta
    }]')"
done

COUNT="$(echo "${ITEMS_JSON}" | jq 'length')"
if [[ "${COUNT}" -gt 0 ]]; then
  PAYLOAD="$(jq -n --argjson items "${ITEMS_JSON}" '{items: $items}')"
  curl -fsS -X POST \
    -H "Authorization: Bearer ${CLOUD_INTERNAL_TOKEN}" \
    -H "Content-Type: application/json" \
    -d "${PAYLOAD}" \
    "${OCTOPUS_SERVER_URL%/}/v1/internal/cloud/usage" >/dev/null
fi

TMP_STATE="${STATE_FILE}.tmp"
jq -n \
  --argjson seq "${NEXT_SEQ}" \
  --argjson containers "${NEW_CONTAINERS_STATE}" \
  '{seq: $seq, containers: $containers}' > "${TMP_STATE}"
mv -f "${TMP_STATE}" "${STATE_FILE}"
