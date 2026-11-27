import React, { useEffect, useState } from 'react';
import {
  Activity,
  Box,
  Cpu,
  FileCode2,
  Flame,
  KeyRound,
  LayoutDashboard,
  LogOut,
  Menu,
  Moon,
  ScrollText,
  Server,
  ShieldCheck,
  Sun,
  Users,
  X,
} from 'lucide-react';
import { api } from '@/api/client';
import { useAuth } from '@/contexts/AuthContext';
import { useTheme } from '@/contexts/ThemeContext';
import { cn } from '@/lib/format';

export type NavSection =
  | 'overview'
  | 'instances'
  | 'templates'
  | 'warm-pools'
  | 'nodes'
  | 'tenants'
  | 'audit-logs';

const NAV_ITEMS: Array<{
  id: NavSection;
  label: string;
  icon: React.ComponentType<{ className?: string }>;
  group: 'Workspace' | 'Infrastructure' | 'Governance';
}> = [
  { id: 'overview', label: 'Overview', icon: LayoutDashboard, group: 'Workspace' },
  { id: 'instances', label: 'Instances', icon: Box, group: 'Workspace' },
  { id: 'templates', label: 'Templates', icon: FileCode2, group: 'Workspace' },
  { id: 'warm-pools', label: 'Warm Pools', icon: Flame, group: 'Infrastructure' },
  { id: 'nodes', label: 'Nodes', icon: Server, group: 'Infrastructure' },
  { id: 'tenants', label: 'Tenants & Keys', icon: Users, group: 'Governance' },
  { id: 'audit-logs', label: 'Audit Logs', icon: ScrollText, group: 'Governance' },
];

export function Layout({
  active,
  onNavigate,
  children,
}: {
  active: NavSection;
  onNavigate: (section: NavSection) => void;
  children: React.ReactNode;
}) {
  const { credentials, maskedToken, logout } = useAuth();
  const { theme, toggleTheme } = useTheme();
  const [mobileOpen, setMobileOpen] = useState(false);
  const [health, setHealth] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    let activeFlag = true;
    const poll = async () => {
      const h = await api.checkHealth();
      if (activeFlag) setHealth(h);
    };
    void poll();
    const timer = window.setInterval(poll, 30000);
    return () => {
      activeFlag = false;
      window.clearInterval(timer);
    };
  }, []);

  const groups: Array<'Workspace' | 'Infrastructure' | 'Governance'> = [
    'Workspace',
    'Infrastructure',
    'Governance',
  ];

  const sidebarContent = (
    <div className="flex h-full flex-col">
      <div className="flex h-14 items-center gap-2.5 border-b border-zinc-200 px-4 dark:border-zinc-800/90">
        <div className="flex h-8 w-8 items-center justify-center rounded-lg bg-sky-500/15 ring-1 ring-sky-500/30">
          <Cpu className="h-4 w-4 text-sky-500" />
        </div>
        <div className="min-w-0">
          <div className="truncate text-sm font-semibold tracking-tight text-zinc-900 dark:text-zinc-100">
            OpenSandbox
          </div>
          <div className="text-[10px] font-medium uppercase tracking-wider text-zinc-500 dark:text-zinc-400">
            Control Plane
          </div>
        </div>
      </div>

      <nav className="flex-1 space-y-5 overflow-y-auto px-3 py-4">
        {groups.map((group) => (
          <div key={group} className="space-y-1">
            <div className="px-2.5 text-[10px] font-semibold uppercase tracking-wider text-zinc-400 dark:text-zinc-500">
              {group}
            </div>
            {NAV_ITEMS.filter((item) => item.group === group).map((item) => {
              const Icon = item.icon;
              const isActive = active === item.id;
              return (
                <button
                  key={item.id}
                  type="button"
                  onClick={() => {
                    onNavigate(item.id);
                    setMobileOpen(false);
                  }}
                  className={cn(
                    'flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-sm font-medium transition-colors cursor-pointer',
                    isActive
                      ? 'bg-sky-500/10 text-sky-700 dark:bg-sky-500/15 dark:text-sky-300'
                      : 'text-zinc-600 hover:bg-zinc-100 hover:text-zinc-900 dark:text-zinc-400 dark:hover:bg-zinc-800/70 dark:hover:text-zinc-100'
                  )}
                >
                  <Icon
                    className={cn(
                      'h-4 w-4 shrink-0',
                      isActive ? 'text-sky-600 dark:text-sky-400' : 'text-zinc-400 dark:text-zinc-500'
                    )}
                  />
                  <span>{item.label}</span>
                </button>
              );
            })}
          </div>
        ))}
      </nav>

      <div className="border-t border-zinc-200 p-3 dark:border-zinc-800/90">
        <div className="mb-2.5 flex items-center justify-between rounded-lg bg-zinc-100/80 px-2.5 py-2 dark:bg-zinc-900">
          <div className="flex min-w-0 items-center gap-2">
            {credentials?.mode === 'bearer' ? (
              <ShieldCheck className="h-3.5 w-3.5 shrink-0 text-violet-500" />
            ) : (
              <KeyRound className="h-3.5 w-3.5 shrink-0 text-sky-500" />
            )}
            <div className="min-w-0">
              <div className="text-[10px] font-medium uppercase tracking-wider text-zinc-500">
                {credentials?.mode === 'bearer' ? 'OIDC Bearer' : 'API Key'}
              </div>
              <div className="truncate font-mono text-[11px] text-zinc-700 dark:text-zinc-300">
                {maskedToken}
              </div>
            </div>
          </div>
          <button
            type="button"
            onClick={logout}
            title="Sign out"
            className="rounded-md p-1.5 text-zinc-500 transition-colors hover:bg-zinc-200 hover:text-rose-600 dark:hover:bg-zinc-800 dark:hover:text-rose-400 cursor-pointer"
          >
            <LogOut className="h-3.5 w-3.5" />
          </button>
        </div>

        <div className="flex items-center justify-between px-1 text-[11px] text-zinc-500 dark:text-zinc-400">
          <a
            href="/metrics"
            target="_blank"
            rel="noreferrer"
            className="inline-flex items-center gap-1 hover:text-zinc-900 dark:hover:text-zinc-200"
          >
            <Activity className="h-3 w-3" />
            /metrics
          </a>
          <a
            href="/openapi/v1.json"
            target="_blank"
            rel="noreferrer"
            className="hover:text-zinc-900 dark:hover:text-zinc-200"
          >
            OpenAPI
          </a>
        </div>
      </div>
    </div>
  );

  return (
    <div className="flex min-h-screen bg-zinc-50 text-zinc-900 dark:bg-zinc-950 dark:text-zinc-100">
      {/* Desktop Sidebar */}
      <aside className="hidden w-60 shrink-0 border-r border-zinc-200 bg-white lg:block dark:border-zinc-800/90 dark:bg-zinc-950">
        <div className="sticky top-0 h-screen">{sidebarContent}</div>
      </aside>

      {/* Mobile Sidebar */}
      {mobileOpen && (
        <div className="fixed inset-0 z-50 flex lg:hidden">
          <div
            className="fixed inset-0 bg-black/60 backdrop-blur-xs"
            onClick={() => setMobileOpen(false)}
          />
          <aside className="relative z-10 w-64 bg-white shadow-2xl dark:bg-zinc-950">
            <button
              type="button"
              onClick={() => setMobileOpen(false)}
              className="absolute top-3.5 right-3 rounded-lg p-1.5 text-zinc-400 hover:bg-zinc-100 dark:hover:bg-zinc-800"
            >
              <X className="h-4 w-4" />
            </button>
            {sidebarContent}
          </aside>
        </div>
      )}

      {/* Main Content */}
      <div className="flex min-w-0 flex-1 flex-col">
        <header className="sticky top-0 z-30 flex h-14 items-center justify-between border-b border-zinc-200 bg-white/85 px-4 backdrop-blur-md lg:px-6 dark:border-zinc-800/90 dark:bg-zinc-950/85">
          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setMobileOpen(true)}
              className="rounded-lg p-1.5 text-zinc-500 hover:bg-zinc-100 lg:hidden dark:hover:bg-zinc-800"
            >
              <Menu className="h-5 w-5" />
            </button>
            <div className="flex items-center gap-2 text-xs text-zinc-500 dark:text-zinc-400">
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
              <span className="hidden sm:inline">Control Plane</span>
              <span className="font-medium text-zinc-700 dark:text-zinc-200">
                {health == null ? 'Connecting…' : health.ok ? 'Healthy' : health.text}
              </span>
            </div>
          </div>

          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={toggleTheme}
              title={`Switch to ${theme === 'dark' ? 'light' : 'dark'} mode`}
              className="rounded-lg border border-zinc-200 bg-white p-1.5 text-zinc-600 transition-colors hover:bg-zinc-100 hover:text-zinc-900 dark:border-zinc-800 dark:bg-zinc-900 dark:text-zinc-400 dark:hover:bg-zinc-800 dark:hover:text-zinc-100 cursor-pointer"
            >
              {theme === 'dark' ? <Sun className="h-4 w-4" /> : <Moon className="h-4 w-4" />}
            </button>
          </div>
        </header>

        <main className="mx-auto w-full max-w-[1440px] flex-1 p-4 lg:p-6">{children}</main>
      </div>
    </div>
  );
}
