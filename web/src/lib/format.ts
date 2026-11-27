export function parseCpuToMillis(value?: string | null): number {
  if (!value) return 0;
  const trimmed = value.trim().toLowerCase();
  if (!trimmed) return 0;
  if (trimmed.endsWith('m')) {
    const n = Number.parseFloat(trimmed.slice(0, -1));
    return Number.isFinite(n) ? Math.max(0, Math.round(n)) : 0;
  }
  const n = Number.parseFloat(trimmed);
  return Number.isFinite(n) ? Math.max(0, Math.round(n * 1000)) : 0;
}

export function formatCpuMillis(millis: number): string {
  if (!Number.isFinite(millis) || millis <= 0) return '0m';
  if (millis >= 1000 && millis % 1000 === 0) {
    return `${millis / 1000} vCPU`;
  }
  if (millis >= 1000) {
    return `${(millis / 1000).toFixed(1)} vCPU`;
  }
  return `${millis}m`;
}

export function parseMemoryToMiB(value?: string | null): number {
  if (!value) return 0;
  const trimmed = value.trim();
  if (!trimmed) return 0;
  const match = trimmed.match(/^(\d+(?:\.\d+)?)\s*([a-zA-Z]*)$/);
  if (!match) return 0;
  const num = Number.parseFloat(match[1]);
  const unit = match[2].toLowerCase();
  if (!Number.isFinite(num)) return 0;
  switch (unit) {
    case 'gi':
    case 'g':
    case 'gb':
      return Math.round(num * 1024);
    case 'mi':
    case 'm':
    case 'mb':
    case '':
      return Math.round(num);
    case 'ki':
    case 'k':
    case 'kb':
      return Math.round(num / 1024);
    case 'ti':
    case 't':
    case 'tb':
      return Math.round(num * 1024 * 1024);
    default:
      return Math.round(num);
  }
}

export function formatMemoryMiB(mib: number): string {
  if (!Number.isFinite(mib) || mib <= 0) return '0 MiB';
  if (mib >= 1024) {
    const gi = mib / 1024;
    return Number.isInteger(gi) ? `${gi} GiB` : `${gi.toFixed(1)} GiB`;
  }
  return `${Math.round(mib)} MiB`;
}

export function formatBytes(bytes?: number | null): string {
  if (bytes == null || !Number.isFinite(bytes)) return '—';
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let val = bytes / 1024;
  let i = 0;
  while (val >= 1024 && i < units.length - 1) {
    val /= 1024;
    i++;
  }
  return `${val.toFixed(val >= 100 ? 0 : 1)} ${units[i]}`;
}

export function formatRelativeTime(iso?: string | null): string {
  if (!iso) return '—';
  const ts = Date.parse(iso);
  if (Number.isNaN(ts)) return iso;
  const diffSec = Math.round((ts - Date.now()) / 1000);
  const abs = Math.abs(diffSec);
  const suffix = diffSec < 0 ? 'ago' : 'from now';
  if (abs < 5) return 'just now';
  if (abs < 60) return `${abs}s ${suffix}`;
  const min = Math.floor(abs / 60);
  if (min < 60) return `${min}m ${suffix}`;
  const hrs = Math.floor(min / 60);
  if (hrs < 24) return `${hrs}h ${suffix}`;
  const days = Math.floor(hrs / 24);
  if (days < 30) return `${days}d ${suffix}`;
  return new Date(ts).toLocaleDateString();
}

export function formatDateTime(iso?: string | null): string {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, {
    year: 'numeric',
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  });
}

export function encodeUtf8Base64(text: string): string {
  const bytes = new TextEncoder().encode(text);
  let binary = '';
  const chunkSize = 0x8000;
  for (let i = 0; i < bytes.length; i += chunkSize) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunkSize));
  }
  return btoa(binary);
}

export function decodeUtf8Base64(base64: string): string {
  if (!base64) return '';
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return new TextDecoder('utf-8', { fatal: false }).decode(bytes);
}

export function percent(used: number, total: number): number {
  if (!total || total <= 0) return 0;
  return Math.min(100, Math.max(0, Math.round((used / total) * 100)));
}

export function cn(...classes: Array<string | false | null | undefined>): string {
  return classes.filter(Boolean).join(' ');
}
