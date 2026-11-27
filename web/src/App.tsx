import { useEffect, useState } from 'react';
import { onUnauthorized } from '@/api/client';
import { AuthProvider, useAuth } from '@/contexts/AuthContext';
import { ThemeProvider } from '@/contexts/ThemeContext';
import { ToastProvider, useToast } from '@/contexts/ToastContext';
import { Layout, type NavSection } from '@/components/Layout';
import { LoginPage } from '@/pages/LoginPage';
import { OverviewPage } from '@/pages/OverviewPage';
import { InstancesPage } from '@/pages/InstancesPage';
import { TemplatesPage } from '@/pages/TemplatesPage';
import { WarmPoolsPage } from '@/pages/WarmPoolsPage';
import { NodesPage } from '@/pages/NodesPage';
import { TenantsPage } from '@/pages/TenantsPage';
import { AuditLogsPage } from '@/pages/AuditLogsPage';

function ConsoleShell() {
  const { isAuthenticated, logout } = useAuth();
  const toast = useToast();
  const [section, setSection] = useState<NavSection>('overview');
  const [deployTemplateId, setDeployTemplateId] = useState<string | null>(null);

  useEffect(() => {
    return onUnauthorized(() => {
      toast.error('Session unauthorized', 'Your API key or token was rejected. Please sign in again.');
      logout();
    });
  }, [logout, toast]);

  if (!isAuthenticated) {
    return <LoginPage />;
  }

  return (
    <Layout active={section} onNavigate={setSection}>
      {section === 'overview' && <OverviewPage onNavigate={setSection} />}
      {section === 'instances' && (
        <InstancesPage
          preselectedTemplateId={deployTemplateId}
          onClearPreselectedTemplate={() => setDeployTemplateId(null)}
        />
      )}
      {section === 'templates' && (
        <TemplatesPage
          onDeployTemplate={(tplId) => {
            setDeployTemplateId(tplId);
            setSection('instances');
          }}
        />
      )}
      {section === 'warm-pools' && <WarmPoolsPage />}
      {section === 'nodes' && <NodesPage />}
      {section === 'tenants' && <TenantsPage />}
      {section === 'audit-logs' && <AuditLogsPage />}
    </Layout>
  );
}

export function App() {
  return (
    <ThemeProvider>
      <AuthProvider>
        <ToastProvider>
          <ConsoleShell />
        </ToastProvider>
      </AuthProvider>
    </ThemeProvider>
  );
}

export default App;
