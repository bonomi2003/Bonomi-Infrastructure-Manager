import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { act } from 'react';
import { ApplicationsPage, type ApplicationsApi } from './ApplicationsPage';
import { buildTheme } from '../theme';
import type { MonitoredApplication } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const NOW = new Date('2026-12-10T12:00:00Z');

const app = (extra: Partial<MonitoredApplication> = {}): MonitoredApplication => ({
  id: 'a1', name: 'Fiado Web', environmentId: 'env', description: 'Portal', syncGroupId: null, dependencies: ['LabDb'], health: 'Down',
  availability24h: 99.5, createdAt: '2026-12-01T00:00:00Z', maintenance: [],
  endpoints: [
    { id: 'e1', kind: 'Live', url: 'https://fiado/health/live', expectedStatus: 200, timeoutMs: 5000, slowMs: 1000, intervalSeconds: 15,
      hasAuthHeader: false, health: 'Healthy', consecutiveFailures: 0, lastDurationMs: 42, lastError: null, lastCheckAt: '2026-12-10T11:59:50Z',
      certificateExpiresAt: '2026-12-15T12:00:00Z' },
    { id: 'e2', kind: 'Ready', url: 'https://fiado/health/ready', expectedStatus: 200, timeoutMs: 5000, slowMs: 1000, intervalSeconds: 15,
      hasAuthHeader: false, health: 'Down', consecutiveFailures: 3, lastDurationMs: 12, lastError: 'HTTP 503 (esperado 200)',
      lastCheckAt: '2026-12-10T11:59:50Z', certificateExpiresAt: null },
  ],
  ...extra,
});

function renderPage({ apps = [app()], canManage = true } = {}) {
  const realtime = createFakeRealtime();
  let current = apps;
  const api: ApplicationsApi = {
    listApplications: vi.fn(() => Promise.resolve(current)),
    createApplication: vi.fn((_b) => Promise.resolve(app())),
    updateApplication: vi.fn((_id: string, _b) => Promise.resolve(app())),
    deleteApplication: vi.fn((_id: string) => Promise.resolve()),
    listOutages: vi.fn((_id: string) => Promise.resolve([
      { endpointId: 'e2', kind: 'Ready', startedAt: '2026-12-10T11:50:00Z', endedAt: null, durationSeconds: 600, lastError: 'HTTP 503' },
    ])),
    listChecks: vi.fn((_id: string) => Promise.resolve([])),
    scheduleMaintenance: vi.fn((_id: string, _s: string, _e: string, _r: string) => Promise.resolve(app())),
    endMaintenance: vi.fn((_id: string, _w: string) => Promise.resolve(app())),
    getApplicationSettings: vi.fn(() => Promise.resolve({ healthCheckRetentionDays: 30 })),
  };
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <ApplicationsPage api={api} canManage={canManage} environmentId="env-1" realtime={realtime} now={() => NOW} />
    </ThemeProvider>,
  );
  return { api, realtime, setApps: (a: MonitoredApplication[]) => { current = a; } };
}

describe('ApplicationsPage', () => {
  it('mostra a retenção dos health checks em uso (SDD §26, D35)', async () => {
    renderPage();
    expect(await screen.findByText(/Resultados brutos guardados por 30 dias/)).toBeInTheDocument();
  });

  it('mostra estado, disponibilidade, erro do endpoint e validade do certificado (RF117–RF121)', async () => {
    renderPage();
    const card = await screen.findByTestId('application');
    expect(within(card).getByText('Fiado Web')).toBeInTheDocument();
    expect(within(card).getAllByText('Fora do ar').length).toBeGreaterThan(0);
    expect(within(card).getByTestId('availability')).toHaveTextContent('99,50%');
    expect(within(card).getByText('HTTP 503 (esperado 200)')).toBeInTheDocument();
    expect(within(card).getByText('5 dias')).toBeInTheDocument();
    expect(within(card).getByText('Depende de LabDb', { exact: false })).toBeInTheDocument();
  });

  it('cria aplicação com endpoints (RF115, RF116)', async () => {
    const { api } = renderPage({ apps: [] });
    await userEvent.click(await screen.findByRole('button', { name: 'Nova aplicação' }));
    await userEvent.type(screen.getByLabelText(/Nome/), 'ERP');
    await userEvent.type(screen.getByLabelText(/Dependências/), 'LabDb, Redis');
    await userEvent.type(screen.getByLabelText('URL'), 'http://erp/health/live');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    await waitFor(() => expect(api.createApplication).toHaveBeenCalled());
    const body = vi.mocked(api.createApplication).mock.calls[0][0];
    expect(body).toMatchObject({ name: 'ERP', environmentId: 'env-1', dependencies: ['LabDb', 'Redis'] });
    expect(body.endpoints[0]).toMatchObject({ kind: 'Live', url: 'http://erp/health/live', intervalSeconds: 15, authHeader: null });
  });

  it('exige URL antes de salvar', async () => {
    const { api } = renderPage({ apps: [] });
    await userEvent.click(await screen.findByRole('button', { name: 'Nova aplicação' }));
    await userEvent.type(screen.getByLabelText(/Nome/), 'ERP');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(await screen.findByText('Informe a URL de cada endpoint.')).toBeInTheDocument();
    expect(api.createApplication).not.toHaveBeenCalled();
  });

  it('inicia e encerra manutenção (RF123)', async () => {
    const { api, setApps, realtime } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Manutenção de Fiado Web' }));
    await userEvent.type(screen.getByLabelText('Motivo'), 'Deploy');
    await userEvent.click(screen.getByRole('button', { name: 'Iniciar agora' }));
    await waitFor(() => expect(api.scheduleMaintenance).toHaveBeenCalledWith('a1', NOW.toISOString(), '2026-12-10T13:00:00.000Z', 'Deploy'));

    setApps([app({ health: 'Maintenance', maintenance: [{ id: 'w1', startsAt: '2026-12-10T11:00:00Z', endsAt: '2026-12-10T13:00:00Z', reason: 'Deploy', createdBy: 'x' }] })]);
    act(() => realtime.emit('applicationChanged', 'a1'));
    await userEvent.click(await screen.findByRole('button', { name: 'Encerrar' }));
    expect(api.endMaintenance).toHaveBeenCalledWith('a1', 'w1');
  });

  it('mostra indisponibilidades no histórico (RF122)', async () => {
    renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Histórico de Fiado Web' }));
    const table = await screen.findByRole('table', { name: 'indisponibilidades' });
    expect(within(table).getByText('Em andamento')).toBeInTheDocument();
    expect(within(table).getByText('10 min')).toBeInTheDocument();
  });

  it('esconde ações sem permissão apps.manage', async () => {
    renderPage({ canManage: false });
    await screen.findByTestId('application');
    expect(screen.queryByRole('button', { name: 'Nova aplicação' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Editar Fiado Web' })).not.toBeInTheDocument();
  });
});
