import { useEffect, useRef, useState } from 'react';
import { Terminal } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import { Plug, PlugZap, RotateCcw, Trash2 } from 'lucide-react';
import { buildTerminalWebSocketUrl } from '@/api/client';
import { Badge, Button } from '@/components/ui';

type ConnState = 'disconnected' | 'connecting' | 'connected' | 'error';

export function InstanceTerminalPanel({ instanceId, isRunning }: { instanceId: string; isRunning: boolean }) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const termRef = useRef<Terminal | null>(null);
  const fitRef = useRef<FitAddon | null>(null);
  const wsRef = useRef<WebSocket | null>(null);
  const [connState, setConnState] = useState<ConnState>('disconnected');
  const [errorMsg, setErrorMsg] = useState<string | null>(null);

  const sendResize = () => {
    const ws = wsRef.current;
    const term = termRef.current;
    if (ws && ws.readyState === WebSocket.OPEN && term) {
      ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
    }
  };

  const disconnect = () => {
    const ws = wsRef.current;
    wsRef.current = null;
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
      ws.close();
    }
    setConnState('disconnected');
  };

  const connect = () => {
    disconnect();
    const term = termRef.current;
    if (!term) return;

    setErrorMsg(null);
    setConnState('connecting');
    term.writeln('\x1b[90mConnecting to sandbox PTY...\x1b[0m');

    const url = buildTerminalWebSocketUrl(instanceId, 'terminal');
    const ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';
    wsRef.current = ws;

    ws.onopen = () => {
      setConnState('connected');
      term.writeln('\x1b[32mConnected.\x1b[0m\r\n');
      fitRef.current?.fit();
      sendResize();
      term.focus();
    };

    ws.onmessage = (event) => {
      if (typeof event.data === 'string') {
        term.write(event.data);
      } else if (event.data instanceof ArrayBuffer) {
        term.write(new Uint8Array(event.data));
      }
    };

    ws.onerror = () => {
      setConnState('error');
      setErrorMsg('WebSocket error. Ensure the instance is running and you have Developer or Admin permissions.');
      term.writeln('\r\n\x1b[31m[WebSocket error]\x1b[0m');
    };

    ws.onclose = (ev) => {
      if (wsRef.current === ws) {
        wsRef.current = null;
        setConnState((prev) => (prev === 'error' ? 'error' : 'disconnected'));
        term.writeln(`\r\n\x1b[90m[Connection closed (code ${ev.code}${ev.reason ? `: ${ev.reason}` : ''})]\x1b[0m`);
      }
    };
  };

  useEffect(() => {
    const el = containerRef.current;
    if (!el) return;

    const term = new Terminal({
      cursorBlink: true,
      fontSize: 13,
      fontFamily: '"JetBrains Mono", ui-monospace, SFMono-Regular, Menlo, monospace',
      theme: {
        background: '#09090b',
        foreground: '#e4e4e7',
        cursor: '#38bdf8',
        selectionBackground: 'rgba(56, 189, 248, 0.25)',
      },
      scrollback: 3000,
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.open(el);
    fit.fit();

    termRef.current = term;
    fitRef.current = fit;

    const disposable = term.onData((data) => {
      const ws = wsRef.current;
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify({ type: 'input', data }));
      }
    });

    const resizeObserver = new ResizeObserver(() => {
      try {
        fit.fit();
        sendResize();
      } catch {
        // ignore resize errors while hidden
      }
    });
    resizeObserver.observe(el);

    if (isRunning) {
      connect();
    } else {
      term.writeln('\x1b[33mInstance is not currently running. Resume or start it before connecting.\x1b[0m');
    }

    return () => {
      disposable.dispose();
      resizeObserver.disconnect();
      disconnect();
      term.dispose();
      termRef.current = null;
      fitRef.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [instanceId]);

  const badgeTone =
    connState === 'connected'
      ? 'emerald'
      : connState === 'connecting'
        ? 'sky'
        : connState === 'error'
          ? 'rose'
          : 'zinc';

  return (
    <div className="flex h-full flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <Badge tone={badgeTone} dot pulse={connState === 'connecting'}>
            {connState}
          </Badge>
          <span className="text-xs text-zinc-500 dark:text-zinc-400">
            WebSocket PTY (<code className="font-mono">/terminal/ws</code>)
          </span>
        </div>
        <div className="flex items-center gap-1.5">
          {connState === 'connected' ? (
            <Button size="xs" variant="secondary" onClick={disconnect}>
              <Plug className="h-3.5 w-3.5" />
              Disconnect
            </Button>
          ) : (
            <Button size="xs" variant="primary" onClick={connect}>
              <PlugZap className="h-3.5 w-3.5" />
              Connect
            </Button>
          )}
          <Button size="xs" variant="secondary" onClick={connect} title="Reconnect">
            <RotateCcw className="h-3.5 w-3.5" />
          </Button>
          <Button
            size="xs"
            variant="ghost"
            onClick={() => termRef.current?.clear()}
            title="Clear terminal"
          >
            <Trash2 className="h-3.5 w-3.5" />
          </Button>
        </div>
      </div>

      {errorMsg && (
        <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-3 py-2 text-xs text-rose-700 dark:text-rose-300">
          {errorMsg}
        </div>
      )}

      <div
        ref={containerRef}
        className="min-h-[380px] flex-1 overflow-hidden rounded-xl border border-zinc-800 bg-zinc-950"
      />
    </div>
  );
}
