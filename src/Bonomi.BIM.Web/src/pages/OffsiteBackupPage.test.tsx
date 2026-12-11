import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { OffsiteBackupPage, type AcronisApi } from './OffsiteBackupPage';
import { buildTheme } from '../theme';
import type { AcronisAccount, AcronisWorkload } from '../api/types';

const bonomi: AcronisAccount = {
  id: 'acc-1', name: 'Bonomi', enabled: true, datacenterUrl: 'https://br01-cloud.acronis.com', clientId: 'client-1', tenantId: null,
  secretConfigured: true, lastSyncAt: '2026-12-10T12:00:00Z', lastAttemptAt: '2026-12-10T12:00:00Z', lastError: null, machines: 2, syncMinutes: 10,
};
const clienteX: AcronisAccount = { ...bonomi, id: 'acc-2', name: 'Cliente X', datacenterUrl: 'https://us5-cloud.acronis.com', clientId: 'client-2', machines: 0, lastError: 'HTTP 401' };
const workloads: AcronisWorkload[] = [
  { id: 'w1', externalId: 'a', name: 'NOTEBOOK', status: 'critical', statusLevel: 2, plans: 'Diário', hasBackupPlan: true, lastBackupRun: null,
    lastBackupSuccess: null, nextBackupRun: null, hoursSinceSuccess: 60, serverId: null, serverName: null, removed: false, updatedAt: '2026-12-10T12:00:00Z',
    integrationId: 'acc-1', integrationName: 'Bonomi' },
  { id: 'w2', externalId: 'b', name: 'sql-01.bonomi.local', status: 'ok', statusLevel: 0, plans: 'Diário SQL', hasBackupPlan: true, lastBackupRun: null,
    lastBackupSuccess: '2026-12-10T07:00:00Z', nextBackupRun: null, hoursSinceSuccess: 5, serverId: 's1', serverName: 'SQL-01', removed: false, updatedAt: '2026-12-10T12:00:00Z',
    integrationId: 'acc-1', integrationName: 'Bonomi' },
];

function renderPage(accounts: AcronisAccount[] = [bonomi], canManage = true) {
  const api: AcronisApi = {
    listAcronisAccounts: vi.fn(() => Promise.resolve(accounts)),
    createAcronisAccount: vi.fn(() => Promise.resolve(clienteX)),
    updateAcronisAccount: vi.fn(() => Promise.resolve(bonomi)),
    deleteAcronisAccount: vi.fn(() => Promise.resolve()),
    testAcronisAccount: vi.fn(() => Promise.resolve({ ok: true, machines: 2, added: 0, removed: 0, error: null })),
    syncAcronisAccount: vi.fn(() => Promise.resolve({ ok: false, machines: 0, added: 0, removed: 0, error: 'Acronis respondeu HTTP 401' })),
    listAcronisWorkloads: vi.fn(() => Promise.resolve(accounts.length ? workloads : [])),
  };
  render(<ThemeProvider theme={buildTheme('dark')}><OffsiteBackupPage api={api} canManage={canManage} /></ThemeProvider>);
  return api;
}

describe('OffsiteBackupPage (SDD §28.4, §32)', () => {
  it('lista as máquinas com estado, idade, conta e servidor ligado', async () => {
    renderPage();
    const sql = (await screen.findByText('sql-01.bonomi.local')).closest('tr')!;
    expect(within(sql).getByText('OK')).toBeInTheDocument();
    expect(within(sql).getByText('há 5 h')).toBeInTheDocument();
    expect(within(sql).getByText('SQL-01')).toBeInTheDocument();
    expect(within(sql).getByText('Bonomi')).toBeInTheDocument();
    const nb = screen.getByText('NOTEBOOK').closest('tr')!;
    expect(within(nb).getByText('Crítico')).toBeInTheDocument();
    expect(within(nb).getByText('há 2 d')).toBeInTheDocument();
    expect(within(nb).getByText('não ligado')).toBeInTheDocument();
  });

  it('mostra cada conta com o seu estado e erro', async () => {
    renderPage([bonomi, clienteX]);
    const x = (await screen.findByTestId('acronis-account-acc-2'));
    expect(within(x).getByText('Cliente X')).toBeInTheDocument();
    expect(within(x).getByText('Com erro')).toBeInTheDocument();
    expect(within(x).getByText(/HTTP 401/)).toBeInTheDocument();
    expect(within(screen.getByTestId('acronis-account-acc-1')).getByText('Ativo')).toBeInTheDocument();
  });

  it('sem conta mostra como começar e adicionar valida o formulário', async () => {
    const api = renderPage([]);
    expect(await screen.findByText(/Nenhuma conta do Acronis configurada/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Adicionar conta' }));
    await userEvent.type(screen.getByLabelText('Nome da conta'), 'Cliente X');
    await userEvent.type(screen.getByLabelText('URL do datacenter'), 'http://us5-cloud.acronis.com');
    await userEvent.type(screen.getByLabelText('Client id'), 'client-2');
    await userEvent.type(screen.getByLabelText('Client secret'), 'segredo');
    expect(screen.getByText('A URL do datacenter precisa ser HTTPS.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Salvar' })).toBeDisabled();
    await userEvent.clear(screen.getByLabelText('URL do datacenter'));
    await userEvent.type(screen.getByLabelText('URL do datacenter'), 'https://us5-cloud.acronis.com');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(api.createAcronisAccount).toHaveBeenCalledWith({
      name: 'Cliente X', enabled: true, datacenterUrl: 'https://us5-cloud.acronis.com', clientId: 'client-2', tenantId: null, clientSecret: 'segredo',
    });
  });

  it('editar mantém o segredo em branco e remover pede confirmação', async () => {
    const api = renderPage([bonomi, clienteX]);
    const x = await screen.findByTestId('acronis-account-acc-2');
    await userEvent.click(within(x).getByRole('button', { name: 'Editar' }));
    const name = screen.getByLabelText('Nome da conta');
    await userEvent.clear(name);
    await userEvent.type(name, 'Bonomi');
    expect(screen.getByText('Já existe uma conta com esse nome.')).toBeInTheDocument();
    await userEvent.clear(name);
    await userEvent.type(name, 'Cliente Y');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(api.updateAcronisAccount).toHaveBeenCalledWith('acc-2', expect.objectContaining({ name: 'Cliente Y', clientSecret: null }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await userEvent.click(within(screen.getByTestId('acronis-account-acc-2')).getByRole('button', { name: 'Remover' }));
    expect(api.deleteAcronisAccount).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Remover conta' }));
    expect(api.deleteAcronisAccount).toHaveBeenCalledWith('acc-2');
  });

  it('testar e sincronizar agem na conta e mostram o resultado', async () => {
    const api = renderPage([bonomi, clienteX]);
    const b = await screen.findByTestId('acronis-account-acc-1');
    await userEvent.click(within(b).getByRole('button', { name: 'Testar conexão' }));
    expect(api.testAcronisAccount).toHaveBeenCalledWith('acc-1');
    expect(await screen.findByText('Bonomi: conexão ok, 2 máquina(s) no Acronis.')).toBeInTheDocument();
    await userEvent.click(within(b).getByRole('button', { name: 'Sincronizar agora' }));
    expect(await screen.findByText('Acronis respondeu HTTP 401')).toBeInTheDocument();
  });

  it('quem não gerencia só vê', async () => {
    renderPage([bonomi], false);
    await screen.findByText('NOTEBOOK');
    expect(screen.queryByRole('button', { name: 'Adicionar conta' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sincronizar agora' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Editar' })).not.toBeInTheDocument();
  });
});
