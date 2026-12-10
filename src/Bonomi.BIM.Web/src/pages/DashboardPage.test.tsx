import { render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { DashboardPage } from './DashboardPage';
import { buildTheme } from '../theme';
import type { DashboardSummary, Incident, MonitoredApplication, SyncGroup } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const summary: DashboardSummary = {
  serversTotal: 4,
  serversOnline: 3,
  serversOffline: 1,
  serversPending: 0,
  serversMaintenance: 0,
  generatedAt: '2026-12-09T14:40:00Z',
  containersRunning: 7,
  containersStopped: 2,
  servers: [
    { id: '1', name: 'APP-01', status: 'Online', purpose: 'Aplicação', metrics: { cpuPercent: 18, memoryPercent: 34, diskPercent: 40, collectedAt: '' } },
    { id: '2', name: 'SQL-02', status: 'Offline', purpose: 'Banco secundário', metrics: null },
  ],
};

function renderPage(load: () => Promise<DashboardSummary>) {
  return render(
    <ThemeProvider theme={buildTheme('dark')}>
      <DashboardPage loadSummary={load} environmentLabel="Fiado Digital / Produção" />
    </ThemeProvider>,
  );
}

describe('DashboardPage', () => {
  it('exibe os indicadores do resumo (RF001)', async () => {
    renderPage(() => Promise.resolve(summary));
    expect(await screen.findByText('3/4')).toBeInTheDocument();
    expect(screen.getByText('Servidores online')).toBeInTheDocument();
    expect(screen.getByText('Fiado Digital / Produção')).toBeInTheDocument();
  });

  it('lista a infraestrutura com CPU e RAM (RF002)', async () => {
    renderPage(() => Promise.resolve(summary));
    expect(await screen.findByText('APP-01')).toBeInTheDocument();
    expect(screen.getByText('18%')).toBeInTheDocument();
    expect(screen.getByText('34%')).toBeInTheDocument();
    expect(screen.getByText('Ativo')).toBeInTheDocument();
    expect(screen.getByText('Offline')).toBeInTheDocument();
  });

  it('mostra erro amigável quando a API falha', async () => {
    renderPage(() => Promise.reject(new Error('HTTP 401')));
    expect(await screen.findByRole('alert')).toHaveTextContent('Não foi possível carregar');
  });

  it('atualiza periodicamente como reserva do tempo real', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const load = vi.fn(() => Promise.resolve(summary));
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DashboardPage loadSummary={load} environmentLabel="x" refreshMs={1000} />
      </ThemeProvider>,
    );
    await waitFor(() => expect(load).toHaveBeenCalledTimes(1));
    await vi.advanceTimersByTimeAsync(1100);
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));
    vi.useRealTimers();
  });

  it('mostra containers ativos e parados (RF003)', async () => {
    renderPage(() => Promise.resolve(summary));
    expect(await screen.findByText('7')).toBeInTheDocument();
    expect(screen.getByText('2 parados')).toBeInTheDocument();
  });

  it('recarrega quando chega evento em tempo real (RF010)', async () => {
    const realtime = createFakeRealtime();
    const load = vi.fn(() => Promise.resolve(summary));
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DashboardPage loadSummary={load} environmentLabel="x" realtime={realtime} />
      </ThemeProvider>,
    );
    await waitFor(() => expect(load).toHaveBeenCalledTimes(1));
    realtime.emit('serverChanged', { id: '1' });
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));
    realtime.emit('containersChanged', '1');
    await waitFor(() => expect(load).toHaveBeenCalledTimes(3));
  });

  it('indica quando está ao vivo', async () => {
    const realtime = createFakeRealtime('connected');
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DashboardPage loadSummary={() => Promise.resolve(summary)} environmentLabel="x" realtime={realtime} />
      </ThemeProvider>,
    );
    expect(await screen.findByText('Ao vivo')).toBeInTheDocument();
  });

  it('mostra sincronização, disponibilidade e incidentes reais em vez de textos provisórios', async () => {
    const group = { id: 'g1', name: 'SQL-02', primaryServerId: '1', primaryServerName: 'APP-01', databases: ['LabDb'], state: 'Healthy',
      isPaused: false, synchronizationIntervalSeconds: 30, warningLagSeconds: 120, criticalLagSeconds: 600, maxLagSeconds: 12,
      lastSuccessfulRestoreAt: null, createdAt: '', replicas: [{ serverName: 'SQL-02' }] } as unknown as SyncGroup;
    const other = { ...group, id: 'g2', name: 'OUTRO-AMBIENTE', primaryServerId: '99' } as SyncGroup;
    const apps = [{ availability24h: 99.5 }, { availability24h: 98.5 }, { availability24h: null }] as unknown as MonitoredApplication[];
    const incidents = [
      { id: 'i1', number: 7, title: 'SQL-02 offline', status: 'Open', severity: 'Critical', openedAt: '2026-12-10T11:00:00Z' },
      { id: 'i2', number: 6, title: 'API lenta', status: 'Resolved', severity: 'Warning', openedAt: '2026-12-10T10:00:00Z' },
    ] as unknown as Incident[];
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DashboardPage loadSummary={() => Promise.resolve(summary)} environmentLabel="Lab"
          loadSyncGroups={() => Promise.resolve([group, other])} loadApplications={() => Promise.resolve(apps)}
          loadIncidents={() => Promise.resolve(incidents)} />
      </ThemeProvider>,
    );
    expect(await screen.findByText('LabDb')).toBeInTheDocument();
    expect(screen.queryByText(/sprint/i)).not.toBeInTheDocument();
    expect(screen.queryByText('OUTRO-AMBIENTE')).not.toBeInTheDocument();
    expect(await screen.findByText('99%')).toBeInTheDocument();
    expect(screen.getByTestId('kpi-incidents')).toHaveTextContent('1');
    expect(screen.getByText(/#7 SQL-02 offline/)).toBeInTheDocument();
  });

  it('sem grupos, diz que não há sincronização configurada', async () => {
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DashboardPage loadSummary={() => Promise.resolve(summary)} environmentLabel="Lab" loadSyncGroups={() => Promise.resolve([])} />
      </ThemeProvider>,
    );
    expect(await screen.findByText(/Nenhum grupo de sincronização/)).toBeInTheDocument();
  });
});
