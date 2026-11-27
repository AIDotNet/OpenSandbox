import React, { useEffect, useState } from 'react';
import { Box, KeyRound, ShieldCheck, Sun, Moon, ArrowRight, AlertCircle, Sparkles } from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useAuth, type AuthMode } from '@/contexts/AuthContext';
import { useTheme } from '@/contexts/ThemeContext';
import { Button, Input } from '@/components/ui';
import { cn } from '@/lib/format';

export function LoginPage() {
  const { login } = useAuth();
  const { theme, toggleTheme } = useTheme();
  const [mode, setMode] = useState<AuthMode>('apiKey');
  const [token, setToken] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [health, setHealth] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    void api.checkHealth().then(setHealth);
  }, []);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    const trimmed = token.trim();
    if (!trimmed) {
      setError(mode === 'apiKey' ? 'Please enter a Control Plane API Key.' : 'Please enter an OIDC Bearer token.');
      return;
    }

    setLoading(true);
    setError(null);
    try {
      await api.verifyCredentials({ mode, token: trimmed });
      login({ mode, token: trimmed });
    } catch (err) {
      if (err instanceof ApiError) {
        if (err.status === 401) {
          setError('Authentication failed: invalid, revoked, or expired credential.');
        } else {
          setError(`${err.code}: ${err.message}`);
        }
      } else {
        setError('Unable to reach OpenSandbox Control Plane. Check that the server is running on port 5290.');
      }
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="relative flex min-h-screen flex-col items-center justify-center overflow-hidden bg-zinc-50 px-4 py-12 dark:bg-zinc-950">
      <div
        className="pointer-events-none absolute inset-0 opacity-40 dark:opacity-30"
        style={{
          backgroundImage:
            'radial-gradient(circle at 20% 20%, rgba(14, 165, 233, 0.16), transparent 40%), radial-gradient(circle at 80% 80%, rgba(139, 92, 246, 0.14), transparent 40%)',
        }}
      />

      <button
        type="button"
        onClick={toggleTheme}
        className="fixed top-4 right-4 z-10 rounded-lg border border-zinc-200 bg-white/80 p-2 text-zinc-600 backdrop-blur-xs transition-colors hover:text-zinc-900 dark:border-zinc-800 dark:bg-zinc-900/80 dark:text-zinc-400 dark:hover:text-zinc-100 cursor-pointer"
        title="Toggle theme"
      >
        {theme === 'dark' ? <Sun className="h-4 w-4" /> : <Moon className="h-4 w-4" />}
      </button>

      <div className="relative z-10 w-full max-w-md">
        <div className="mb-8 flex flex-col items-center text-center">
          <div className="mb-4 flex h-12 w-12 items-center justify-center rounded-2xl bg-sky-500/10 ring-1 ring-sky-500/30">
            <Box className="h-6 w-6 text-sky-500" />
          </div>
          <h1 className="text-2xl font-semibold tracking-tight text-zinc-900 dark:text-zinc-50">
            OpenSandbox Control Plane
          </h1>
          <p className="mt-1.5 text-sm text-zinc-500 dark:text-zinc-400">
            Multi-node sandbox orchestration, templates &amp; preview gateway
          </p>
        </div>

        <div className="rounded-2xl border border-zinc-200 bg-white/90 p-6 shadow-xl shadow-black/5 backdrop-blur-md dark:border-zinc-800 dark:bg-zinc-900/80 dark:shadow-black/30">
          <div className="mb-5 grid grid-cols-2 gap-1 rounded-xl bg-zinc-100 p-1 dark:bg-zinc-950/80">
            <button
              type="button"
              onClick={() => {
                setMode('apiKey');
                setError(null);
              }}
              className={cn(
                'flex items-center justify-center gap-1.5 rounded-lg py-2 text-xs font-medium transition-all cursor-pointer',
                mode === 'apiKey'
                  ? 'bg-white text-zinc-900 shadow-xs dark:bg-zinc-800 dark:text-zinc-100'
                  : 'text-zinc-500 hover:text-zinc-800 dark:text-zinc-400 dark:hover:text-zinc-200'
              )}
            >
              <KeyRound className="h-3.5 w-3.5" />
              API Key
            </button>
            <button
              type="button"
              onClick={() => {
                setMode('bearer');
                setError(null);
              }}
              className={cn(
                'flex items-center justify-center gap-1.5 rounded-lg py-2 text-xs font-medium transition-all cursor-pointer',
                mode === 'bearer'
                  ? 'bg-white text-zinc-900 shadow-xs dark:bg-zinc-800 dark:text-zinc-100'
                  : 'text-zinc-500 hover:text-zinc-800 dark:text-zinc-400 dark:hover:text-zinc-200'
              )}
            >
              <ShieldCheck className="h-3.5 w-3.5" />
              OIDC Bearer
            </button>
          </div>

          <form onSubmit={handleSubmit} className="space-y-4">
            <div className="space-y-1.5">
              <div className="flex items-center justify-between">
                <label className="text-xs font-medium text-zinc-700 dark:text-zinc-300">
                  {mode === 'apiKey' ? 'Control Plane API Key' : 'OIDC JWT Bearer Token'}
                </label>
                {mode === 'apiKey' && (
                  <button
                    type="button"
                    onClick={() => setToken('osp_admin_dev_key')}
                    className="inline-flex items-center gap-1 text-[11px] font-medium text-sky-600 hover:text-sky-500 dark:text-sky-400 cursor-pointer"
                  >
                    <Sparkles className="h-3 w-3" />
                    Use dev key
                  </button>
                )}
              </div>
              <Input
                type="password"
                autoFocus
                autoComplete="off"
                value={token}
                onChange={(e) => setToken(e.target.value)}
                placeholder={mode === 'apiKey' ? 'osp_admin_dev_key' : 'eyJhbGciOiJSUzI1NiIs...'}
                className="font-mono text-xs"
              />
              <p className="text-[11px] text-zinc-500 dark:text-zinc-400">
                {mode === 'apiKey'
                  ? 'Sent as OPEN-SANDBOX-API-KEY header on all /api/v1/* requests.'
                  : 'Sent as Authorization: Bearer <token> header for OIDC-enabled control planes.'}
              </p>
            </div>

            {error && (
              <div className="flex items-start gap-2 rounded-lg border border-rose-500/30 bg-rose-500/10 px-3 py-2.5 text-xs text-rose-700 dark:text-rose-300">
                <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
                <span>{error}</span>
              </div>
            )}

            <Button type="submit" variant="primary" loading={loading} className="w-full py-2.5">
              <span>Sign in to Console</span>
              <ArrowRight className="h-4 w-4" />
            </Button>
          </form>
        </div>

        <div className="mt-5 flex items-center justify-between px-1 text-xs text-zinc-500 dark:text-zinc-400">
          <div className="flex items-center gap-2">
            <span
              className={cn(
                'h-2 w-2 rounded-full',
                health == null
                  ? 'bg-zinc-400'
                  : health.ok
                    ? 'bg-emerald-500'
                    : 'bg-rose-500'
              )}
            />
            <span>
              Control Plane:{' '}
              <strong className="font-medium text-zinc-700 dark:text-zinc-300">
                {health == null ? 'Checking…' : health.ok ? 'Healthy' : 'Unreachable'}
              </strong>
            </span>
          </div>
          <a
            href="/openapi/v1.json"
            target="_blank"
            rel="noreferrer"
            className="hover:text-zinc-900 dark:hover:text-zinc-200"
          >
            OpenAPI Spec
          </a>
        </div>
      </div>
    </div>
  );
}
