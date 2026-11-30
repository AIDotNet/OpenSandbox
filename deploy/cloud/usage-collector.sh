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

# Per-container residential egress byte counters live in the inet osb_egress
# nftables table as named counters ct_<sanitized-container-name> (see osb-egress).
declare -A RESI_COUNTERS=()
if command -v nft >/dev/null 2>&1 && nft list table inet osb_egress >/dev/null 2>&1; then
  while read -r cname cbytes; do
    [[ -n "${cname}" ]] && RESI_COUNTERS["${cname}"]="${cbytes}"
  done < <(nft list table inet osb_egress 2>/dev/null | awk '
    /counter ct_/ {name=$2; inblock=1}
    inblock && /bytes/ {for(i=1;i<=NF;i++) if($i=="bytes") {print name, $(i+1); break}; inblock=0}
' )
fi

for cid in ${CONTAINER_IDS}; do
  INSPECT="$(docker_api "/containers/${cid}/json" 2>/dev/null || true)"
  [[ -z "${INSPECT}" ]] && continue

  MACHINE_ID="$(echo "${INSPECT}" | jq -r '(.Config.Env // [])[] | select(startswith("OCTOPUS_MACHINE_ID=")) | sub("^OCTOPUS_MACHINE_ID=";"")' | head -n 1)"
  SANDBOX_ID="$(echo "${INSPECT}" | jq -r '.Config.Labels["opensandbox.id"] // ""')"
  [[ -z "${MACHINE_ID}" && -z "${SANDBOX_ID}" ]] && continue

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
  RESI_TOTAL="${RESI_COUNTERS[ct_${SANITIZED}]:-0}"
  PREV_RESI="$(echo "${PREV_STATE}" | jq -r --arg id "${cid}" '.containers[$id].resi // 0')"
  RESI_DELTA="$(( RESI_TOTAL >= PREV_RESI ? RESI_TOTAL - PREV_RESI : RESI_TOTAL ))"

  DISK_BYTES=0
  if [[ -n "${MACHINE_ID}" && -d "${VOLUME_ROOT}/octo-home-${MACHINE_ID}/data" ]]; then
    DISK_BYTES="$(du -sb "${VOLUME_ROOT}/octo-home-${MACHINE_ID}/data" 2>/dev/null | awk '{print $1}' || echo 0)"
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
