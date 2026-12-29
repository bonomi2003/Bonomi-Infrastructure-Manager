import { ServersPage } from './pages/ServersPage';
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
import { EnvironmentsPage } from './pages/EnvironmentsPage';
import { UsersPage } from './pages/UsersPage';
import { ProfilePage } from './pages/ProfilePage';
import { OffsiteBackupPage } from './pages/OffsiteBackupPage';
import { DEFAULT_ENVIRONMENT_ID, ENVIRONMENT_KEY, environmentLabel, pickEnvironment } from './lib/environments';
import Typography from '@mui/material/Typography';
import Paper from '@mui/material/Paper';
import { LoginPage } from './pages/LoginPage';
import { MfaSetupPage } from './pages/MfaSetupPage';
import { buildTheme, type ThemeMode } from './theme';
import { createApiClient } from './api/client';
import { createDashboardRealtime, type RealtimeSource } from './api/realtime';
import type { CurrentUser, EnvironmentInfo } from './api/types';

const TOKEN_KEY = 'bim.token';
const IMPLEMENTED = ['Visão geral', 'Servidores', 'Containers', 'Bancos', 'Backup externo', 'Sincronização', 'Failover', 'Aplicações', 'Incidentes', 'Alertas', 'Auditoria', 'Usuários', 'Meus dados', 'Configurações'];

export default function App() {
  const [mode, setMode] = useState<ThemeMode>(() => (localStorage.getItem('bim.theme') as ThemeMode) ?? 'dark');
  const [token, setToken] = useState<string | null>(() => sessionStorage.getItem(TOKEN_KEY));
  const [user, setUser] = useState<CurrentUser | null>(null);
  const [page, setPage] = useState('Visão geral');
  const [notice, setNotice] = useState<string | null>(null);
  const [mfaSetup, setMfaSetup] = useState(false);
  const [realtime, setRealtime] = useState<RealtimeSource | undefined>(undefined);
  const [environments, setEnvironments] = useState<EnvironmentInfo[]>([]);
  const [environmentId, setEnvironmentId] = useState<string | null>(() => localStorage.getItem(ENVIRONMENT_KEY));
  const theme = useMemo(() => buildTheme(mode), [mode]);

  const logout = useCallback(() => {
    sessionStorage.removeItem(TOKEN_KEY);
    setToken(null);
    setUser(null);
    setMfaSetup(false);
    setPage('Visão geral');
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

  // Projetos e ambientes (SDD §19.1): o seletor da barra filtra o painel (RF009).
  const loadEnvironments = useCallback(async () => {
    const list = await api.listEnvironments().catch(() => [] as EnvironmentInfo[]);
    setEnvironments(list);
    setEnvironmentId((current) => pickEnvironment(list, current));
  }, [api]);
  useEffect(() => { if (ready) void loadEnvironments(); }, [ready, loadEnvironments]);
  const changeEnvironment = (id: string) => {
    localStorage.setItem(ENVIRONMENT_KEY, id);
    setEnvironmentId(id);
  };
  const currentEnvironment = environments.find((e) => e.id === environmentId);
  const loadSummary = useCallback(() => api.getDashboardSummary(environmentId), [api, environmentId]);
  const appsApi = useMemo(() => ({
    ...api,
    listApplications: async () => (await api.listApplications()).filter((a) => !environmentId || a.environmentId === environmentId),
  }), [api, environmentId]);

  const toggle = () => {
    const next = mode === 'dark' ? 'light' : 'dark';
    localStorage.setItem('bim.theme', next);
    setMode(next);
  };

  const onLoggedIn = (t: string) => {
    sessionStorage.setItem(TOKEN_KEY, t);
    setNotice(null);
    setToken(t);
  };

  let content;
  if (!token) content = <LoginPage login={api.login} onLoggedIn={onLoggedIn} notice={notice} />;
  else if (!user) content = <Box sx={{ display: 'grid', placeItems: 'center', minHeight: '100vh' }}><CircularProgress /></Box>;
  else if (mfaSetup || (user.mfaRequired && !user.mfaSatisfied))
    content = <MfaSetupPage email={user.email} getSharedKey={api.getSharedKey} enable={api.enableTwoFactor} onDone={logout} required={user.mfaRequired} />;
  else
    content = (
      <AppShell mode={mode} onToggleMode={toggle} userEmail={user.email} onLogout={logout} selected={page} onSelect={setPage}
        hidden={user.permissions.includes('users.manage') ? [] : ['Usuários']}
        environments={environments} environmentId={environmentId} onEnvironmentChange={changeEnvironment}>
        {page === 'Visão geral' && (
          <DashboardPage key={environmentId ?? 'todos'} loadSummary={loadSummary} environmentLabel={environmentLabel(currentEnvironment)} realtime={realtime}
            loadSyncGroups={api.listSyncGroups} loadApplications={appsApi.listApplications} loadIncidents={api.listIncidents} />
        )}
        {page === 'Servidores' && (
          <ServersPage key={environmentId ?? 'todos'} api={api} environments={environments} environmentId={environmentId}
            canWrite={user.permissions.includes('servers.write')} canRevoke={user.permissions.includes('agents.revoke')} realtime={realtime} />
        )}
        {page === 'Containers' && (
          <ContainersPage loadContainers={api.listContainers} runAction={api.containerAction}
            canOperate={user.permissions.includes('docker.operate')} realtime={realtime}
            tools={api} canReadLogs={user.permissions.includes('docker.logs')} />
        )}
        {page === 'Bancos' && (
          <DatabasesPage loadDatabases={api.listDatabases} loadBackups={api.listBackups} requestBackup={api.requestBackup}
            canRunBackups={user.permissions.includes('backups.run')} realtime={realtime}
            loadRestoreTests={api.listRestoreTests} requestRestoreTest={api.requestRestoreTest}
            loadBackupPolicy={api.getBackupPolicy} saveBackupPolicy={api.saveBackupPolicy}
            pointInTime={api} canRestore={user.permissions.includes('restores.run')}
            sqlTools={api} canDiagnose={user.permissions.includes('databases.diagnose')} canManageDatabases={user.permissions.includes('databases.manage')} />
        )}
        {page === 'Backup externo' && <OffsiteBackupPage api={api} canManage={user.permissions.includes('alerts.manage')} />}
        {page === 'Sincronização' && (
          <SyncPage loadGroups={api.listSyncGroups} loadOperations={api.listSyncOperations} pause={api.pauseSyncGroup}
            resume={api.resumeSyncGroup} canManage={user.permissions.includes('sync.manage')} loadServers={api.listServers}
            loadDatabases={api.listDatabases} createGroup={api.createSyncGroup} realtime={realtime}
            changeShippingPath={api.changeShippingPath} removeGroup={api.removeSyncGroup} folders={api}
            addSecondary={api.addSyncSecondary} />
        )}
        {page === 'Failover' && (
          <FailoverPage api={{ ...api, loadGroups: api.listSyncGroups, loadServers: api.listServers }} userEmail={user.email} userId={user.id} canRequest={user.permissions.includes('failover.request')}
            canApprove={user.permissions.includes('failover.approve')} canManage={user.permissions.includes('sync.manage')} realtime={realtime} />
        )}
        {page === 'Aplicações' && (
          <ApplicationsPage key={environmentId ?? 'todos'} api={appsApi} canManage={user.permissions.includes('apps.manage')}
            environmentId={environmentId ?? DEFAULT_ENVIRONMENT_ID} realtime={realtime} />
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
        {page === 'Usuários' && user.permissions.includes('users.manage') && (
          <UsersPage api={api} currentUserId={user.id} onOpenProfile={() => setPage('Meus dados')} />
        )}
        {page === 'Meus dados' && (
          <ProfilePage api={api} user={user} onChanged={() => void api.me().then(setUser).catch(() => undefined)}
            onSessionEnded={(text) => { logout(); setNotice(text); }} onSetupMfa={() => setMfaSetup(true)} />
        )}
        {page === 'Configurações' && (
          <EnvironmentsPage api={api} canManage={user.permissions.includes('environments.manage')} onChanged={() => void loadEnvironments()} />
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
