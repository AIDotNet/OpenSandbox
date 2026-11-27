import React, { useEffect, useRef, useState } from 'react';
import { Play, Square, Trash2, Terminal as TerminalIcon } from 'lucide-react';
import { streamInstanceCommand, ApiError } from '@/api/client';
import { Badge, Button, Input } from '@/components/ui';
import { cn } from '@/lib/format';

interface OutputLine {
  id: number;
  kind: 'cmd' | 'stdout' | 'stderr' | 'system' | 'error';
  text: string;
}

const PRESETS = ['uname -a', 'ls -la /', 'env', 'ps aux', 'df -h'];

let lineCounter = 1;

export function InstanceExecPanel({ instanceId }: { instanceId: string }) {
  const [command, setCommand] = useState('uname -a && ls -la');
  const [workingDirectory, setWorkingDirectory] = useState('');
  const [user, setUser] = useState('');
  const [timeoutSeconds, setTimeoutSeconds] = useState('60');
  const [running, setRunning] = useState(false);
  const [lastExitCode, setLastExitCode] = useState<number | null>(null);
  const [lines, setLines] = useState<OutputLine[]>([]);
  const abortRef = useRef<AbortController | null>(null);
  const outputEndRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    outputEndRef.current?.scrollIntoView({ behavior: 'smooth' });
  }, [lines]);

  useEffect(() => {
    return () => {
      abortRef.current?.abort();
    };
  }, [instanceId]);

  const append = (kind: OutputLine['kind'], text: string) => {
    setLines((prev) => [...prev, { id: lineCounter++, kind, text }]);
  };

  const handleRun = async (e?: React.FormEvent) => {
    e?.preventDefault();
    const cmd = command.trim();
    if (!cmd || running) return;

    const controller = new AbortController();
    abortRef.current = controller;
    setRunning(true);
    setLastExitCode(null);
    append('cmd', `$ ${cmd}`);

    try {
      const parsedTimeout = Number.parseInt(timeoutSeconds, 10);
      await streamInstanceCommand(
        instanceId,
        {
          command: cmd,
          workingDirectory: workingDirectory.trim() || undefined,
          user: user.trim() || undefined,
          timeoutSeconds: Number.isFinite(parsedTimeout) && parsedTimeout > 0 ? parsedTimeout : undefined,
        },
        (evt) => {
          if (evt.type === 'stdout' && evt.data != null) {
            append('stdout', evt.data);
          } else if (evt.type === 'stderr' && evt.data != null) {
            append('stderr', evt.data);
          } else if (evt.type === 'exit') {
            const code = evt.exitCode ?? 0;
            setLastExitCode(code);
            append('system', `Process exited with code ${code}`);
          } else if (evt.type === 'error') {
            append('error', evt.data ?? 'Stream error');
          } else if (evt.data) {
            append('stdout', evt.data);
          }
        },
        controller.signal
      );
    } catch (err) {
      if ((err as Error).name === 'AbortError') {
        append('system', 'Execution cancelled by user.');
      } else if (err instanceof ApiError) {
        append('error', `${err.code}: ${err.message}`);
      } else {
        append('error', (err as Error).message || 'Command execution failed.');
      }
    } finally {
      abortRef.current = null;
      setRunning(false);
    }
  };

  return (
    <div className="flex h-full flex-col gap-3">
      <form onSubmit={handleRun} className="space-y-2.5">
        <div className="flex gap-2">
          <div className="relative flex-1">
            <TerminalIcon className="pointer-events-none absolute top-2.5 left-3 h-4 w-4 text-zinc-400" />
            <Input
              value={command}
              onChange={(e) => setCommand(e.target.value)}
              placeholder="Enter shell command to stream..."
              className="pl-9 font-mono text-xs"
            />
          </div>
          {running ? (
            <Button type="button" variant="danger" onClick={() => abortRef.current?.abort()}>
              <Square className="h-3.5 w-3.5" />
              Stop
            </Button>
          ) : (
            <Button type="submit" variant="primary" disabled={!command.trim()}>
              <Play className="h-3.5 w-3.5" />
              Run SSE
            </Button>
          )}
        </div>

        <div className="grid grid-cols-1 gap-2 sm:grid-cols-3">
          <Input
            value={workingDirectory}
            onChange={(e) => setWorkingDirectory(e.target.value)}
            placeholder="Working dir (e.g. /app)"
            className="font-mono text-xs"
          />
          <Input
            value={user}
            onChange={(e) => setUser(e.target.value)}
            placeholder="User (optional)"
            className="font-mono text-xs"
          />
          <Input
            type="number"
            min={1}
            max={600}
            value={timeoutSeconds}
            onChange={(e) => setTimeoutSeconds(e.target.value)}
            placeholder="Timeout (sec)"
            className="font-mono text-xs"
          />
        </div>

        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-1.5">
            <span className="text-[11px] text-zinc-500">Quick:</span>
            {PRESETS.map((preset) => (
              <button
                key={preset}
                type="button"
                onClick={() => setCommand(preset)}
                className="rounded-md border border-zinc-200 bg-zinc-100 px-2 py-0.5 font-mono text-[11px] text-zinc-600 transition-colors hover:border-sky-500/40 hover:text-sky-600 dark:border-zinc-800 dark:bg-zinc-900 dark:text-zinc-400 dark:hover:text-sky-400 cursor-pointer"
              >
                {preset}
              </button>
            ))}
          </div>
          <div className="flex items-center gap-2">
            {running && (
              <Badge tone="sky" dot pulse>
                Streaming
              </Badge>
            )}
            {lastExitCode !== null && !running && (
              <Badge tone={lastExitCode === 0 ? 'emerald' : 'rose'}>Exit {lastExitCode}</Badge>
            )}
            <Button size="xs" variant="ghost" onClick={() => setLines([])}>
              <Trash2 className="h-3.5 w-3.5" />
              Clear
            </Button>
          </div>
        </div>
      </form>

      <div className="min-h-[340px] flex-1 overflow-y-auto rounded-xl border border-zinc-800 bg-zinc-950 p-3.5 font-mono text-xs leading-relaxed text-zinc-200">
        {lines.length === 0 ? (
          <div className="flex h-full items-center justify-center text-zinc-500">
            Run a command to stream live stdout/stderr over Server-Sent Events.
          </div>
        ) : (
          <div className="space-y-0.5">
            {lines.map((line) => (
              <pre
                key={line.id}
                className={cn(
                  'whitespace-pre-wrap break-all',
                  line.kind === 'cmd' && 'mt-2 font-semibold text-sky-400 first:mt-0',
                  line.kind === 'stdout' && 'text-zinc-200',
                  line.kind === 'stderr' && 'text-amber-300',
                  line.kind === 'error' && 'text-rose-400',
                  line.kind === 'system' && 'text-zinc-500 italic'
                )}
              >
                {line.text}
              </pre>
            ))}
            <div ref={outputEndRef} />
          </div>
        )}
      </div>
    </div>
  );
}
