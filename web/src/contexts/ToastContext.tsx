import React, { createContext, useCallback, useContext, useState } from 'react';
import { CheckCircle2, AlertCircle, Info, X } from 'lucide-react';
import { cn } from '@/lib/format';

export type ToastVariant = 'success' | 'error' | 'info';

interface ToastItem {
  id: number;
  title: string;
  description?: string;
  variant: ToastVariant;
}

interface ToastContextValue {
  toast: (title: string, options?: { description?: string; variant?: ToastVariant }) => void;
  success: (title: string, description?: string) => void;
  error: (title: string, description?: string) => void;
  info: (title: string, description?: string) => void;
}

const ToastContext = createContext<ToastContextValue | null>(null);

let nextId = 1;

export function ToastProvider({ children }: { children: React.ReactNode }) {
  const [toasts, setToasts] = useState<ToastItem[]>([]);

  const dismiss = useCallback((id: number) => {
    setToasts((prev) => prev.filter((t) => t.id !== id));
  }, []);

  const toast = useCallback(
    (title: string, options?: { description?: string; variant?: ToastVariant }) => {
      const id = nextId++;
      const variant = options?.variant ?? 'info';
      setToasts((prev) => [...prev.slice(-4), { id, title, description: options?.description, variant }]);
      window.setTimeout(() => {
        dismiss(id);
      }, variant === 'error' ? 6000 : 4000);
    },
    [dismiss]
  );

  const success = useCallback(
    (title: string, description?: string) => toast(title, { description, variant: 'success' }),
    [toast]
  );
  const error = useCallback(
    (title: string, description?: string) => toast(title, { description, variant: 'error' }),
    [toast]
  );
  const info = useCallback(
    (title: string, description?: string) => toast(title, { description, variant: 'info' }),
    [toast]
  );

  return (
    <ToastContext.Provider value={{ toast, success, error, info }}>
      {children}
      <div
        aria-live="polite"
        className="pointer-events-none fixed right-4 bottom-4 z-[100] flex w-full max-w-sm flex-col gap-2"
      >
        {toasts.map((item) => (
          <div
            key={item.id}
            className={cn(
              'pointer-events-auto flex items-start gap-3 rounded-xl border px-4 py-3 shadow-lg backdrop-blur-md transition-all',
              item.variant === 'success' &&
                'border-emerald-500/30 bg-white/95 text-zinc-900 dark:bg-zinc-900/95 dark:text-zinc-100',
              item.variant === 'error' &&
                'border-rose-500/40 bg-white/95 text-zinc-900 dark:bg-zinc-900/95 dark:text-zinc-100',
              item.variant === 'info' &&
                'border-zinc-200 bg-white/95 text-zinc-900 dark:border-zinc-700 dark:bg-zinc-900/95 dark:text-zinc-100'
            )}
          >
            <div className="mt-0.5 shrink-0">
              {item.variant === 'success' && <CheckCircle2 className="h-4 w-4 text-emerald-500" />}
              {item.variant === 'error' && <AlertCircle className="h-4 w-4 text-rose-500" />}
              {item.variant === 'info' && <Info className="h-4 w-4 text-sky-500" />}
            </div>
            <div className="min-w-0 flex-1">
              <p className="text-sm font-medium leading-snug">{item.title}</p>
              {item.description && (
                <p className="mt-0.5 break-words text-xs text-zinc-500 dark:text-zinc-400">
                  {item.description}
                </p>
              )}
            </div>
            <button
              type="button"
              onClick={() => dismiss(item.id)}
              className="shrink-0 rounded-md p-0.5 text-zinc-400 transition-colors hover:bg-zinc-100 hover:text-zinc-700 dark:hover:bg-zinc-800 dark:hover:text-zinc-200"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
        ))}
      </div>
    </ToastContext.Provider>
  );
}

export function useToast() {
  const ctx = useContext(ToastContext);
  if (!ctx) throw new Error('useToast must be used inside ToastProvider');
  return ctx;
}
