import { useMemo, useState } from 'react';
import CssBaseline from '@mui/material/CssBaseline';
import { ThemeProvider } from '@mui/material/styles';
import { AppShell } from './components/AppShell';
import { DashboardPage } from './pages/DashboardPage';
import { buildTheme, type ThemeMode } from './theme';
import { createApiClient } from './api/client';

const api = createApiClient({
  baseUrl: import.meta.env.VITE_API_BASE_URL ?? '',
  // Em desenvolvimento, usa a mesma chave padrão de appsettings.Development.json da API.
  apiKey: localStorage.getItem('bim.apiKey')
    ?? import.meta.env.VITE_ADMIN_API_KEY
    ?? (import.meta.env.DEV ? 'dev-admin-key' : ''),
});

export default function App() {
  const [mode, setMode] = useState<ThemeMode>(() => (localStorage.getItem('bim.theme') as ThemeMode) ?? 'dark');
  const theme = useMemo(() => buildTheme(mode), [mode]);

  const toggle = () => {
    const next = mode === 'dark' ? 'light' : 'dark';
    localStorage.setItem('bim.theme', next);
    setMode(next);
  };

  return (
    <ThemeProvider theme={theme}>
      <CssBaseline />
      <AppShell mode={mode} onToggleMode={toggle}>
        <DashboardPage loadSummary={api.getDashboardSummary} environmentLabel="Fiado Digital / Produção" />
      </AppShell>
    </ThemeProvider>
  );
}
