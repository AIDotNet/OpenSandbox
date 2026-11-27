import React, { createContext, useCallback, useContext, useMemo, useState } from 'react';

export type AuthMode = 'apiKey' | 'bearer';

export interface AuthCredentials {
  mode: AuthMode;
  token: string;
}

interface AuthContextValue {
  credentials: AuthCredentials | null;
  isAuthenticated: boolean;
  login: (creds: AuthCredentials) => void;
  logout: () => void;
  maskedToken: string;
}

const STORAGE_KEY = 'opensandbox.controlplane.auth';

const AuthContext = createContext<AuthContextValue | null>(null);

function loadStoredCredentials(): AuthCredentials | null {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<AuthCredentials>;
    if ((parsed.mode === 'apiKey' || parsed.mode === 'bearer') && typeof parsed.token === 'string' && parsed.token.trim()) {
      return { mode: parsed.mode, token: parsed.token.trim() };
    }
    return null;
  } catch {
    return null;
  }
}

export function getStoredCredentials(): AuthCredentials | null {
  return loadStoredCredentials();
}

export function AuthProvider({ children }: { children: React.ReactNode }) {
  const [credentials, setCredentials] = useState<AuthCredentials | null>(() => loadStoredCredentials());

  const login = useCallback((creds: AuthCredentials) => {
    const normalized: AuthCredentials = {
      mode: creds.mode,
      token: creds.token.trim(),
    };
    localStorage.setItem(STORAGE_KEY, JSON.stringify(normalized));
    setCredentials(normalized);
  }, []);

  const logout = useCallback(() => {
    localStorage.removeItem(STORAGE_KEY);
    setCredentials(null);
  }, []);

  const maskedToken = useMemo(() => {
    if (!credentials?.token) return '';
    const t = credentials.token;
    if (t.length <= 12) return `${t.slice(0, 4)}••••`;
    return `${t.slice(0, 10)}••••${t.slice(-4)}`;
  }, [credentials]);

  return (
    <AuthContext.Provider
      value={{
        credentials,
        isAuthenticated: Boolean(credentials?.token),
        login,
        logout,
        maskedToken,
      }}
    >
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  const ctx = useContext(AuthContext);
  if (!ctx) throw new Error('useAuth must be used inside AuthProvider');
  return ctx;
}
