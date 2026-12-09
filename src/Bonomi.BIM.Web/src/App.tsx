import { useCallback, useEffect, useMemo, useState } from 'react';
import Box from '@mui/material/Box';
import CircularProgress from '@mui/material/CircularProgress';
import CssBaseline from '@mui/material/CssBaseline';
import { ThemeProvider } from '@mui/material/styles';
import { AppShell } from './components/AppShell';
import { DashboardPage } from './pages/DashboardPage';
import { LoginPage } from './pages/LoginPage';
import { MfaSetupPage } from './pages/MfaSetupPage';
import { buildTheme, type ThemeMode } from './theme';
import { createApiClient } from './api/client';
import type { CurrentUser } from './api/types';

const TOKEN_KEY = 'bim.token';

export default function App() {
  const [mode, setMode] = useState<ThemeMode>(() => (localStorage.getItem('bim.theme') as ThemeMode) ?? 'dark');
  const [token, setToken] = useState<string | null>(() => sessionStorage.getItem(TOKEN_KEY));
  const [user, setUser] = useState<CurrentUser | null>(null);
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
      <AppShell mode={mode} onToggleMode={toggle} userEmail={user.email} onLogout={logout}>
        <DashboardPage loadSummary={api.getDashboardSummary} environmentLabel="Fiado Digital / Produção" />
      </AppShell>
    );

  return (
    <ThemeProvider theme={theme}>
      <CssBaseline />
      {content}
    </ThemeProvider>
  );
}
