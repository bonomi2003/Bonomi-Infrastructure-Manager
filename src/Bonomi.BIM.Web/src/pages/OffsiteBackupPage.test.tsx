import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { OffsiteBackupPage, type AcronisApi } from './OffsiteBackupPage';
import { buildTheme } from '../theme';
import type { AcronisIntegration, AcronisWorkload } from '../api/types';

const configured: AcronisIntegration = {
  configured: true, enabled: true, datacenterUrl: 'https://br01-cloud.acronis.com', clientId: 'client-1', tenantId: null,
  secretConfigured: true, lastSyncAt: '2026-12-10T12:00:00Z', lastAttemptAt: '2026-12-10T12:00:00Z', lastError: null, machines: 2, syncMinutes: 10,
};
const empty: AcronisIntegration = { ...configured, configured: false, enabled: false, datacenterUrl: null, clientId: null, secretConfigured: false, lastSyncAt: null, machines: 0 };
const workloads: AcronisWorkload[] = [
  { id: 'w1', externalId: 'a', name: 'NOTEBOOK', status: 'critical', statusLevel: 2, plans: 'Diário', hasBackupPlan: true, lastBackupRun: null,
    lastBackupSuccess: null, nextBackupRun: null, hoursSinceSuccess: 60, serverId: null, serverName: null, removed: false, updatedAt: '2026-12-10T12:00:00Z' },
  { id: 'w2', externalId: 'b', name: 'sql-01.bonomi.local', status: 'ok', statusLevel: 0, plans: 'Diário SQL', hasBackupPlan: true, lastBackupRun: null,
    lastBackupSuccess: '2026-12-10T07:00:00Z', nextBackupRun: null, hoursSinceSuccess: 5, serverId: 's1', serverName: 'SQL-01', removed: false, updatedAt: '2026-12-10T12:00:00Z' },
];

function renderPage(integration = configured, canManage = true) {
  const api: AcronisApi = {
    getAcronis: vi.fn(() => Promise.resolve(integration)),
    saveAcronis: vi.fn(() => Promise.resolve(configured)),
    testAcronis: vi.fn(() => Promise.resolve({ ok: true, machines: 2, added: 0, removed: 0, error: null })),
    syncAcronis: vi.fn(() => Promise.resolve({ ok: false, machines: 0, added: 0, removed: 0, error: 'Acronis respondeu HTTP 401' })),
    listAcronisWorkloads: vi.fn(() => Promise.resolve(integration.configured ? workloads : [])),
  };
  render(<ThemeProvider theme={buildTheme('dark')}><OffsiteBackupPage api={api} canManage={canManage} /></ThemeProvider>);
  return api;
}

describe('OffsiteBackupPage (SDD §28.4)', () => {
  it('lista as máquinas com estado, idade e servidor ligado', async () => {
    renderPage();
    const sql = (await screen.findByText('sql-01.bonomi.local')).closest('tr')!;
    expect(within(sql).getByText('OK')).toBeInTheDocument();
    expect(within(sql).getByText('há 5 h')).toBeInTheDocument();
    expect(within(sql).getByText('SQL-01')).toBeInTheDocument();
    const nb = screen.getByText('NOTEBOOK').closest('tr')!;
    expect(within(nb).getByText('Crítico')).toBeInTheDocument();
    expect(within(nb).getByText('há 2 d')).toBeInTheDocument();
    expect(within(nb).getByText('não ligado')).toBeInTheDocument();
  });

  it('sem configuração mostra como começar e o formulário valida', async () => {
    const api = renderPage(empty);
    expect(await screen.findByText(/Acronis ainda não configurado/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Configurar' }));
    await userEvent.type(screen.getByLabelText('URL do datacenter'), 'http://br01-cloud.acronis.com');
    await userEvent.type(screen.getByLabelText('Client id'), 'client-1');
    await userEvent.type(screen.getByLabelText('Client secret'), 'segredo');
    expect(screen.getByText('A URL do datacenter precisa ser HTTPS.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Salvar' })).toBeDisabled();
    await userEvent.clear(screen.getByLabelText('URL do datacenter'));
    await userEvent.type(screen.getByLabelText('URL do datacenter'), 'https://br01-cloud.acronis.com');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(api.saveAcronis).toHaveBeenCalledWith({
      enabled: true, datacenterUrl: 'https://br01-cloud.acronis.com', clientId: 'client-1', tenantId: null, clientSecret: 'segredo',
    });
  });

  it('testar mostra o resultado e falha de sincronização aparece como erro', async () => {
    renderPage();
    await screen.findByText('NOTEBOOK');
    await userEvent.click(screen.getByRole('button', { name: 'Testar conexão' }));
    expect(await screen.findByText('Conexão ok: 2 máquina(s) no Acronis.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Sincronizar agora' }));
    expect(await screen.findByText('Acronis respondeu HTTP 401')).toBeInTheDocument();
  });

  it('quem não gerencia só vê', async () => {
    renderPage(configured, false);
    await screen.findByText('NOTEBOOK');
    expect(screen.queryByRole('button', { name: 'Configurar' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sincronizar agora' })).not.toBeInTheDocument();
  });
});
