import { useCallback, useEffect, useMemo, useState } from 'react';
import Box from '@mui/material/Box';
import CircularProgress from '@mui/material/CircularProgress';
import CssBaseline from '@mui/material/CssBaseline';
import { ThemeProvider } from '@mui/material/styles';
import { AppShell } from './components/AppShell';
import { DashboardPage } from './pages/DashboardPage';
import { ContainersPage } from './pages/ContainersPage';
import { DatabasesPage } from './pages/DatabasesPage';
import { SyncPage } from './pages/SyncPage';
import { FailoverPage } from './pages/FailoverPage';
import { ApplicationsPage } from './pages/ApplicationsPage';
import { IncidentsPage } from './pages/IncidentsPage';
import { AlertsPage } from './pages/AlertsPage';
import { AuditPage } from './pages/AuditPage';
import Typography from '@mui/material/Typography';
import Paper from '@mui/material/Paper';
import { LoginPage } from './pages/LoginPage';
import { MfaSetupPage } from './pages/MfaSetupPage';
import { buildTheme, type ThemeMode } from './theme';
import { createApiClient } from './api/client';
import { createDashboardRealtime, type RealtimeSource } from './api/realtime';
import type { CurrentUser } from './api/types';

const TOKEN_KEY = 'bim.token';
// Ainda não há cadastro de ambientes: as aplicações usam o ambiente configurado no build (padrão: o do laboratório).
const ENVIRONMENT_ID = import.meta.env.VITE_ENVIRONMENT_ID ?? '00000000-0000-0000-0000-00000000001a';
const IMPLEMENTED = ['Visão geral', 'Containers', 'Bancos', 'Sincronização', 'Failover', 'Aplicações', 'Incidentes', 'Alertas', 'Auditoria'];

export default function App() {
  const [mode, setMode] = useState<ThemeMode>(() => (localStorage.getItem('bim.theme') as ThemeMode) ?? 'dark');
  const [token, setToken] = useState<string | null>(() => sessionStorage.getItem(TOKEN_KEY));
  const [user, setUser] = useState<CurrentUser | null>(null);
  const [page, setPage] = useState('Visão geral');
  const [realtime, setRealtime] = useState<RealtimeSource | undefined>(undefined);
  const theme = useMemo(() => buildTheme(mode), [mode]);

  const logout = useCallback(() => {
    sessionStorage.removeItem(TOKEN_KEY);
    setToken(null);
    setUser(null);
  }, []);

  const api = useMemo(() => createApiClient({
    baseUrl: import.meta.env.VITE_API_BASE_URL ?? '',
    getToken: () => sessionStorage.getItem(TOKEN_KEY),
    onUnauthorized: logout,
  }), [logout]);

  useEffect(() => {
    if (token) api.me().then(setUser).catch(() => logout());
  }, [token, api, logout]);

  // Uma conexão SignalR por sessão autenticada (RF010).
  const ready = !!user && (!user.mfaRequired || user.mfaSatisfied);
  useEffect(() => {
    if (!ready) return;
    const rt = createDashboardRealtime(import.meta.env.VITE_API_BASE_URL ?? '', () => sessionStorage.getItem(TOKEN_KEY));
    setRealtime(rt);
    return () => { void rt.stop(); setRealtime(undefined); };
  }, [ready]);

  const toggle = () => {
    const next = mode === 'dark' ? 'light' : 'dark';
    localStorage.setItem('bim.theme', next);
    setMode(next);
  };

  const onLoggedIn = (t: string) => {
    sessionStorage.setItem(TOKEN_KEY, t);
    setToken(t);
  };

  let content;
  if (!token) content = <LoginPage login={api.login} onLoggedIn={onLoggedIn} />;
  else if (!user) content = <Box sx={{ display: 'grid', placeItems: 'center', minHeight: '100vh' }}><CircularProgress /></Box>;
  else if (user.mfaRequired && !user.mfaSatisfied)
    content = <MfaSetupPage email={user.email} getSharedKey={api.getSharedKey} enable={api.enableTwoFactor} onDone={logout} />;
  else
    content = (
      <AppShell mode={mode} onToggleMode={toggle} userEmail={user.email} onLogout={logout} selected={page} onSelect={setPage}>
        {page === 'Visão geral' && (
          <DashboardPage loadSummary={api.getDashboardSummary} environmentLabel="Fiado Digital / Produção" realtime={realtime} />
        )}
        {page === 'Containers' && (
          <ContainersPage loadContainers={api.listContainers} runAction={api.containerAction}
            canOperate={user.permissions.includes('docker.operate')} realtime={realtime} />
        )}
        {page === 'Bancos' && (
          <DatabasesPage loadDatabases={api.listDatabases} loadBackups={api.listBackups} requestBackup={api.requestBackup}
            canRunBackups={user.permissions.includes('backups.run')} realtime={realtime}
            loadRestoreTests={api.listRestoreTests} requestRestoreTest={api.requestRestoreTest} />
        )}
        {page === 'Sincronização' && (
          <SyncPage loadGroups={api.listSyncGroups} loadOperations={api.listSyncOperations} pause={api.pauseSyncGroup}
            resume={api.resumeSyncGroup} canManage={user.permissions.includes('sync.manage')} loadServers={api.listServers}
            loadDatabases={api.listDatabases} createGroup={api.createSyncGroup} realtime={realtime} />
        )}
        {page === 'Failover' && (
          <FailoverPage api={{ ...api, loadGroups: api.listSyncGroups, loadServers: api.listServers }} userEmail={user.email} canRequest={user.permissions.includes('failover.request')}
            canApprove={user.permissions.includes('failover.approve')} canManage={user.permissions.includes('sync.manage')} realtime={realtime} />
        )}
        {page === 'Aplicações' && (
          <ApplicationsPage api={api} canManage={user.permissions.includes('apps.manage')} environmentId={ENVIRONMENT_ID} realtime={realtime} />
        )}
        {page === 'Incidentes' && (
          <IncidentsPage api={api} userEmail={user.email} canManage={user.permissions.includes('incidents.manage')} realtime={realtime} />
        )}
        {page === 'Alertas' && <AlertsPage api={api} canManage={user.permissions.includes('alerts.manage')} />}
        {page === 'Auditoria' && (
          user.permissions.includes('audit.read') ? <AuditPage api={api} /> : (
            <Paper sx={{ p: 3 }}><Typography variant="body2" color="text.secondary">Sem permissão para ver a auditoria.</Typography></Paper>
          )
        )}
        {!IMPLEMENTED.includes(page) && (
          <Paper sx={{ p: 3 }}>
            <Typography variant="h6" sx={{ fontWeight: 700 }}>{page}</Typography>
            <Typography variant="body2" color="text.secondary">Módulo previsto no plano de sprints (docs/SDD.md §9).</Typography>
          </Paper>
        )}
      </AppShell>
    );

  return (
    <ThemeProvider theme={theme}>
      <CssBaseline />
      {content}
    </ThemeProvider>
  );
}
