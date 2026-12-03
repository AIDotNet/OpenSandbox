#!/usr/bin/env python3
"""Per-container transparent TCP redirector to an upstream SOCKS5 proxy.

Listens on a local port; for each redirected connection, recovers the original
destination via SO_ORIGINAL_DST, opens a SOCKS5 user/pass-authenticated CONNECT
tunnel through the upstream residential proxy, and pipes bytes both ways.

Usage: osb-resi-redir.py <listen-port> <proxy-host> <proxy-port> <user> <pass> [bytes-file]
"""
import ipaddress
import os
import socket
import struct
import sys
import threading

SO_ORIGINAL_DST = 80
SOL_IP = 0
BLOCKED_IPS_FILE = "/etc/opensandbox/egress/blocked-ips.conf"


def load_blocked_networks():
    nets = []
    if os.path.isfile(BLOCKED_IPS_FILE):
        try:
            with open(BLOCKED_IPS_FILE, "r") as f:
                for raw in f:
                    line = raw.split("#", 1)[0].strip()
                    if not line:
                        continue
                    try:
                        nets.append(ipaddress.ip_network(line, strict=False))
                    except ValueError:
                        pass
        except OSError:
            pass
    return nets


BLOCKED_NETWORKS = load_blocked_networks()


def is_blocked_dst(ip_str):
    try:
        addr = ipaddress.ip_address(ip_str)
    except ValueError:
        return True
    if addr.is_private or addr.is_loopback or addr.is_link_local or addr.is_multicast or addr.is_reserved or addr.is_unspecified:
        return True
    for net in BLOCKED_NETWORKS:
        if addr in net:
            return True
    return False


def log(msg):
    sys.stderr.write(msg + "\n")
    sys.stderr.flush()


def original_dst(conn):
    odestdata = conn.getsockopt(SOL_IP, SO_ORIGINAL_DST, 16)
    family, port = struct.unpack_from("!HH", odestdata[:4])
    ip = socket.inet_ntoa(odestdata[4:8])
    return ip, port


class ByteCounter:
    """Cumulative proxied bytes, flushed periodically to a state file for the
    usage collector. Survives neither restarts nor re-applies; the collector
    treats a decreased value as a reset (same as interface counters)."""

    def __init__(self):
        self.total = 0
        self.lock = threading.Lock()

    def add(self, n):
        with self.lock:
            self.total += n

    def snapshot(self):
        with self.lock:
            return self.total


COUNTER = ByteCounter()


def flush_loop(path):
    while True:
        try:
            tmp = path + ".tmp"
            with open(tmp, "w") as f:
                f.write(str(COUNTER.snapshot()))
            os.replace(tmp, path)
        except OSError:
            pass
        threading.Event().wait(2)


def pipe(src, dst):
    try:
        while True:
            data = src.recv(65536)
            if not data:
                break
            dst.sendall(data)
            COUNTER.add(len(data))
    except OSError:
        pass
    finally:
        for s in (src, dst):
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


def recv_exact(conn, n, stage=""):
    buf = b""
    while len(buf) < n:
        chunk = conn.recv(n - len(buf))
        if not chunk:
            raise OSError("unexpected EOF from proxy at " + stage)
        buf += chunk
    return buf


def socks5_connect(proxy_host, proxy_port, user, password, dst_ip, dst_port, timeout=15):
    upstream = socket.create_connection((proxy_host, proxy_port), timeout=timeout)
    upstream.sendall(bytes([0x05, 0x01, 0x02]))
    reply = recv_exact(upstream, 2, "method-select")
    if reply[0] != 0x05 or reply[1] != 0x02:
        raise OSError("proxy does not offer user/pass auth")
    u = user.encode()
    p = password.encode()
    upstream.sendall(bytes([0x01, len(u)]) + u + bytes([len(p)]) + p)
    auth = recv_exact(upstream, 2, "auth")
    if auth[1] != 0x00:
        raise OSError("proxy auth rejected")
    upstream.sendall(bytes([0x05, 0x01, 0x00, 0x01]) + socket.inet_aton(dst_ip) + struct.pack("!H", dst_port))
    head = recv_exact(upstream, 4, "connect-reply")
    if head[1] != 0x00:
        raise OSError("proxy connect failed rc=%d" % head[1])
    if head[3] == 0x01:
        recv_exact(upstream, 6)
    elif head[3] == 0x04:
        recv_exact(upstream, 18)
    else:
        lenb = recv_exact(upstream, 1)
        recv_exact(upstream, lenb[0] + 2)
    return upstream


def handle(client, cfg):
    upstream = None
    try:
        dst_ip, dst_port = original_dst(client)
        if is_blocked_dst(dst_ip):
            log("blocked dst %s:%d" % (dst_ip, dst_port))
            return
        log("orig dst %s:%d" % (dst_ip, dst_port))
        upstream = socks5_connect(cfg[2], int(cfg[3]), cfg[4], cfg[5], dst_ip, dst_port)
        client.settimeout(None)
        upstream.settimeout(None)
        t = threading.Thread(target=pipe, args=(client, upstream), daemon=True)
        t.start()
        pipe(upstream, client)
        t.join(timeout=5)
    except OSError as e:
        log("conn drop: %s" % e)
    except Exception as e:
        log("conn error: %r" % e)
    finally:
        for s in (client, upstream):
            if s is not None:
                try:
                    s.close()
                except OSError:
                    pass


def main():
    port = int(sys.argv[1])
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind(("0.0.0.0", port))
    listener.listen(128)
    if len(sys.argv) > 6:
        threading.Thread(target=flush_loop, args=(sys.argv[6],), daemon=True).start()
    log("osb-resi-redir listening on %d" % port)
    while True:
        client, peer = listener.accept()
        log("accepted from %s" % (peer,))
        threading.Thread(target=handle, args=(client, sys.argv), daemon=True).start()


if __name__ == "__main__":
    main()
