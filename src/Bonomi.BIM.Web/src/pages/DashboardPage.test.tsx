import { render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { DashboardPage } from './DashboardPage';
import { buildTheme } from '../theme';
import type { DashboardSummary } from '../api/types';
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
});
