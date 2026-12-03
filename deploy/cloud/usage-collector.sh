#!/usr/bin/env python3
"""
OpenSandbox Cloud Usage Collector (Docker Engine Unix Socket -> Octopus-Server).

High-concurrency Python 3 implementation replacing the serial bash+curl+jq loop:
- Samples running managed containers in parallel via Unix-socket HTTP (ThreadPoolExecutor)
- Computes positive RX/TX/CPU/residential-byte deltas since the previous tick
- Uses O(1) xfs_quota report when available, or TTL-cached `du -sb` (default 300s) on ext4
  so 300+ containers per node complete in ~1-2s instead of timing out serially.

Required env: OCTOPUS_SERVER_URL, CLOUD_INTERNAL_TOKEN
Optional env: NODE_ID, DOCKER_SOCKET, VOLUME_ROOT, STATE_FILE, EGRESS_STATE_DIR, DISK_CACHE_SECONDS
"""
import concurrent.futures
import http.client
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import time
import urllib.parse
import urllib.request

DOCKER_API_VERSION = os.environ.get("DOCKER_API_VERSION", "v1.44")
DOCKER_SOCKET = os.environ.get("DOCKER_SOCKET", "/var/run/docker.sock")
VOLUME_ROOT = os.environ.get("VOLUME_ROOT", "/var/lib/opensandbox/volumes").rstrip("/")
STATE_FILE = os.environ.get("STATE_FILE", "/var/lib/opensandbox/usage-state.json")
EGRESS_STATE_DIR = os.environ.get("EGRESS_STATE_DIR", "/etc/opensandbox/egress")
DISK_CACHE_SECONDS = int(os.environ.get("DISK_CACHE_SECONDS", "300"))
SAFE_RE = re.compile(r"[^a-zA-Z0-9_-]")


class UnixHTTPConnection(http.client.HTTPConnection):
    def __init__(self, socket_path: str, timeout: float = 15.0):
        super().__init__("localhost", timeout=timeout)
        self._socket_path = socket_path

    def connect(self):
        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        sock.settimeout(self.timeout)
        sock.connect(self._socket_path)
        self.sock = sock


def docker_get_json(path: str):
    conn = UnixHTTPConnection(DOCKER_SOCKET, timeout=15.0)
    try:
        conn.request("GET", f"/{DOCKER_API_VERSION}{path}")
        resp = conn.getresponse()
        body = resp.read()
        if resp.status != 200:
            return None
        return json.loads(body)
    except Exception:
        return None
    finally:
        conn.close()


def read_xfs_quotas():
    used_by_prj = {}
    if not shutil.which("xfs_quota") or not os.path.isdir(VOLUME_ROOT):
        return used_by_prj
    try:
        proc = subprocess.run(
            ["xfs_quota", "-x", "-c", "report -pbN", VOLUME_ROOT],
            capture_output=True,
            text=True,
            timeout=10,
            check=False,
        )
        for line in proc.stdout.splitlines():
            parts = line.split()
            if len(parts) < 2:
                continue
            prj_raw = parts[0].lstrip("#")
            if prj_raw.isdigit() and parts[1].isdigit():
                used_by_prj[prj_raw] = int(parts[1]) * 1024
    except Exception:
        pass
    return used_by_prj


def read_int_file(path: str) -> int:
    try:
        with open(path, "r", encoding="utf-8") as f:
            raw = f.read().strip()
            return int(raw) if raw.isdigit() else 0
    except OSError:
        return 0


def compute_disk_bytes(volume_name: str, xfs_used_by_prj: dict, prev_disk_cache: dict, now_ts: float):
    if not volume_name:
        return 0, None
    data_dir = os.path.join(VOLUME_ROOT, volume_name, "data")
    if not os.path.isdir(data_dir):
        return 0, None

    meta_file = os.path.join(VOLUME_ROOT, volume_name, ".opensandbox-volume.json")
    if os.path.isfile(meta_file):
        try:
            with open(meta_file, "r", encoding="utf-8") as f:
                meta = json.load(f)
            prj_id = str(meta.get("xfsProjectId") or "")
            if prj_id and prj_id in xfs_used_by_prj:
                return xfs_used_by_prj[prj_id], {"bytes": xfs_used_by_prj[prj_id], "ts": now_ts}
        except Exception:
            pass

    cached = prev_disk_cache.get(volume_name)
    if isinstance(cached, dict) and (now_ts - float(cached.get("ts", 0))) < DISK_CACHE_SECONDS:
        return int(cached.get("bytes", 0)), cached

    try:
        proc = subprocess.run(["du", "-sb", data_dir], capture_output=True, text=True, timeout=30, check=False)
        if proc.returncode == 0 and proc.stdout:
            first = proc.stdout.split()[0]
            if first.isdigit():
                val = int(first)
                return val, {"bytes": val, "ts": now_ts}
    except Exception:
        pass

    if isinstance(cached, dict):
        return int(cached.get("bytes", 0)), cached
    return 0, None


def read_fast_kernel_stats(pid: int):
    """Read container CPU seconds and non-loopback RX/TX bytes directly from cgroup v2 + /proc/<pid>/net/dev.
    Eliminates expensive Docker /stats calls (~1000x faster at 200+ containers/node).
    Returns (cpu_sec, rx_total, tx_total) or None to fall back to Docker /stats."""
    if not pid or pid <= 0:
        return None
    try:
        cg_rel = ""
        with open(f"/proc/{pid}/cgroup", "r", encoding="utf-8") as f:
            for line in f:
                parts = line.strip().split(":", 2)
                if len(parts) == 3 and parts[0] == "0":
                    cg_rel = parts[2]
                    break
        if not cg_rel:
            return None

        usage_usec = None
        with open(f"/sys/fs/cgroup{cg_rel}/cpu.stat", "r", encoding="utf-8") as f:
            for line in f:
                if line.startswith("usage_usec "):
                    usage_usec = int(line.split()[1])
                    break
        if usage_usec is None:
            return None

        rx_total = 0
        tx_total = 0
        with open(f"/proc/{pid}/net/dev", "r", encoding="utf-8") as f:
            for line in f:
                if ":" not in line:
                    continue
                iface, rest = line.split(":", 1)
                iface = iface.strip()
                if iface == "lo":
                    continue
                cols = rest.split()
                if len(cols) >= 9:
                    rx_total += int(cols[0])
                    tx_total += int(cols[8])

        return (usage_usec // 1_000_000, rx_total, tx_total)
    except Exception:
        return None


def sample_container(cid: str, node_id: str, next_seq: int, prev_containers: dict, prev_disk_cache: dict, xfs_used: dict, now_ts: float):
    insp = docker_get_json(f"/containers/{cid}/json")
    if not insp:
        return None

    cfg = insp.get("Config") or {}
    labels = cfg.get("Labels") or {}
    env_map = {}
    for entry in cfg.get("Env") or []:
        if isinstance(entry, str) and "=" in entry:
            k, v = entry.split("=", 1)
            env_map[k] = v

    machine_id = env_map.get("OCTOPUS_MACHINE_ID", "")
    storage_id = labels.get("opensandbox.meta.storageId") or env_map.get("OCTOPUS_STORAGE_ID", "")
    sandbox_id = labels.get("opensandbox.id", "")
    if not machine_id and not sandbox_id:
        return None

    volume_name = labels.get("opensandbox.meta.volumeName", "")
    if not volume_name:
        root_prefix = VOLUME_ROOT + "/"
        for m in insp.get("Mounts") or []:
            if m.get("Type") == "bind":
                src = m.get("Source") or ""
                if src.startswith(root_prefix):
                    rel = src[len(root_prefix):]
                    volume_name = rel.split("/", 1)[0]
                    break
    if not volume_name and machine_id:
        volume_name = f"octo-home-{machine_id}"

    pid = int((insp.get("State") or {}).get("Pid") or 0)
    fast = read_fast_kernel_stats(pid)
    if fast is not None:
        cpu_sec, rx_total, tx_total = fast
    else:
        stats = docker_get_json(f"/containers/{cid}/stats?stream=false&one-shot=true")
        if not stats:
            return None

        rx_total = 0
        tx_total = 0
        for net in (stats.get("networks") or {}).values():
            if isinstance(net, dict):
                rx_total += int(net.get("rx_bytes") or 0)
                tx_total += int(net.get("tx_bytes") or 0)

        cpu_ns = int(((stats.get("cpu_stats") or {}).get("cpu_usage") or {}).get("total_usage") or 0)
        cpu_sec = cpu_ns // 1_000_000_000

    ctr_name = (insp.get("Name") or "").lstrip("/")
    sanitized = SAFE_RE.sub("", ctr_name)[:40]
    resi_total = read_int_file(os.path.join(EGRESS_STATE_DIR, f"{sanitized}.bytes"))

    prev = prev_containers.get(cid) or {}
    prev_rx = int(prev.get("rx") or 0)
    prev_tx = int(prev.get("tx") or 0)
    prev_cpu = int(prev.get("cpu") or 0)
    prev_resi = int(prev.get("resi") or 0)

    rx_delta = rx_total - prev_rx if rx_total >= prev_rx else rx_total
    tx_delta = tx_total - prev_tx if tx_total >= prev_tx else tx_total
    cpu_delta = cpu_sec - prev_cpu if cpu_sec >= prev_cpu else cpu_sec
    resi_delta = resi_total - prev_resi if resi_total >= prev_resi else resi_total

    disk_bytes, disk_cache_entry = compute_disk_bytes(volume_name, xfs_used, prev_disk_cache, now_ts)

    state_entry = {
        "rx": rx_total,
        "tx": tx_total,
        "cpu": cpu_sec,
        "resi": resi_total,
    }
    image_digest = insp.get("Image") or None
    image_label_version = labels.get("org.opencontainers.image.version") or None
    base_image_version = labels.get("org.octopus.base-image-version") or None

    item = {
        "machineId": machine_id or None,
        "sandboxId": sandbox_id or None,
        "storageId": storage_id or None,
        "volumeName": volume_name or None,
        "nodeId": node_id,
        "seq": next_seq,
        "rxBytesDelta": rx_delta,
        "txBytesDelta": tx_delta,
        "cpuSecondsDelta": cpu_delta,
        "diskUsedBytes": disk_bytes,
        "residentialBytesDelta": resi_delta,
        "imageDigest": image_digest,
        "imageLabelVersion": image_label_version,
        "baseImageVersion": base_image_version,
    }
    return cid, state_entry, item, volume_name, disk_cache_entry


def inspect_latest_image() -> dict:
    image_ref = os.environ.get("CLOUD_DEFAULT_IMAGE", "octopus-cloud-host:latest").strip() or "octopus-cloud-host:latest"
    info = docker_get_json(f"/images/{urllib.parse.quote(image_ref, safe='')}/json")
    if not isinstance(info, dict):
        return {}
    labels = (info.get("Config") or {}).get("Labels") or {}
    return {
        "latestImageDigest": info.get("Id") or None,
        "latestImageVersion": labels.get("org.opencontainers.image.version") or None,
        "latestBaseImageVersion": labels.get("org.octopus.base-image-version") or None,
    }


def main() -> int:
    server_url = os.environ.get("OCTOPUS_SERVER_URL", "").strip()
    token = os.environ.get("CLOUD_INTERNAL_TOKEN", "").strip()
    if not server_url or not token:
        print("OCTOPUS_SERVER_URL and CLOUD_INTERNAL_TOKEN are required", file=sys.stderr)
        return 1

    node_id = os.environ.get("NODE_ID") or socket.gethostname().split(".")[0]
    os.makedirs(os.path.dirname(STATE_FILE) or "/var/lib/opensandbox", exist_ok=True)

    prev_state = {"seq": 0, "containers": {}, "diskCache": {}}
    if os.path.isfile(STATE_FILE):
        try:
            with open(STATE_FILE, "r", encoding="utf-8") as f:
                loaded = json.load(f)
                if isinstance(loaded, dict):
                    prev_state = loaded
        except Exception:
            pass

    next_seq = int(prev_state.get("seq") or 0) + 1
    prev_containers = prev_state.get("containers") or {}
    prev_disk_cache = prev_state.get("diskCache") or {}

    containers = docker_get_json('/containers/json?filters=%7B%22label%22%3A%5B%22opensandbox.managed%3Dtrue%22%5D%7D')
    if containers is None:
        return 1

    cids = [c.get("Id") for c in containers if c.get("Id")]
    xfs_used = read_xfs_quotas()
    now_ts = time.time()

    items = []
    new_containers_state = {}
    new_disk_cache = {}

    if cids:
        max_workers = min(16, max(1, len(cids)))
        with concurrent.futures.ThreadPoolExecutor(max_workers=max_workers) as pool:
            futures = [
                pool.submit(
                    sample_container,
                    cid,
                    node_id,
                    next_seq,
                    prev_containers,
                    prev_disk_cache,
                    xfs_used,
                    now_ts,
                )
                for cid in cids
            ]
            for fut in concurrent.futures.as_completed(futures):
                res = fut.result()
                if not res:
                    continue
                cid, state_entry, item, vol_name, disk_entry = res
                new_containers_state[cid] = state_entry
                items.append(item)
                if vol_name and disk_entry is not None:
                    new_disk_cache[vol_name] = disk_entry

    latest_img = inspect_latest_image()
    if items or latest_img.get("latestImageDigest"):
        body = {
            "nodeId": node_id,
            "items": items,
            "latestImageDigest": latest_img.get("latestImageDigest"),
            "latestImageVersion": latest_img.get("latestImageVersion"),
            "latestBaseImageVersion": latest_img.get("latestBaseImageVersion"),
        }
        payload = json.dumps(body).encode("utf-8")
        req = urllib.request.Request(
            f"{server_url.rstrip('/')}/v1/internal/cloud/usage",
            data=payload,
            method="POST",
            headers={
                "Authorization": f"Bearer {token}",
                "Content-Type": "application/json",
            },
        )
        with urllib.request.urlopen(req, timeout=30) as resp:
            resp.read()

    tmp_file = f"{STATE_FILE}.tmp"
    with open(tmp_file, "w", encoding="utf-8") as f:
        json.dump(
            {"seq": next_seq, "containers": new_containers_state, "diskCache": new_disk_cache},
            f,
            separators=(",", ":"),
        )
    os.replace(tmp_file, STATE_FILE)
    return 0


if __name__ == "__main__":
    sys.exit(main())
