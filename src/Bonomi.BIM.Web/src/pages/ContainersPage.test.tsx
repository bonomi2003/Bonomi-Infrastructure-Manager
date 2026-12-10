import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { ContainersPage } from './ContainersPage';
import { buildTheme } from '../theme';
import type { Container, ContainerAction, OperationAccepted } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const containers: Container[] = [
  { id: 'c1', serverId: 's1', serverName: 'APP-01', shortId: 'aaaaaaaaaaaa', name: 'fiado-api', image: 'fiado/api:1.4.2',
    state: 'Running', status: 'Up 3 hours', cpuPercent: 4.5, memoryBytes: 300 * 1024 * 1024, reportedAt: '2026-12-09T20:00:00Z' },
  { id: 'c2', serverId: 's1', serverName: 'APP-01', shortId: 'bbbbbbbbbbbb', name: 'worker', image: 'fiado/worker:1.0',
    state: 'Exited', status: 'Exited (0) 2 hours ago', cpuPercent: null, memoryBytes: null, reportedAt: '2026-12-09T20:00:00Z' },
  { id: 'c3', serverId: 's2', serverName: 'SQL-01', shortId: 'cccccccccccc', name: 'agent01', image: 'bim/agent:1.0',
    state: 'Running', status: 'Up 1 hour', cpuPercent: 1, memoryBytes: 50 * 1024 * 1024, reportedAt: '2026-12-09T20:00:00Z' },
];

const accepted: OperationAccepted = { operationId: 'op1', status: 'Pending', operationType: 'RestartContainer', message: 'ok' };

type Run = (id: string, action: ContainerAction, key: string) => Promise<OperationAccepted>;

function renderPage(opts: { canOperate?: boolean; load?: () => Promise<Container[]> } = {}) {
  const realtime = createFakeRealtime();
  const run = vi.fn<Run>(() => Promise.resolve(accepted));
  const load = opts.load ?? vi.fn(() => Promise.resolve(containers));
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <ContainersPage loadContainers={load} runAction={run} canOperate={opts.canOperate ?? true} realtime={realtime} />
    </ThemeProvider>,
  );
  return { realtime, run, load };
}

describe('ContainersPage', () => {
  it('lista containers com servidor, imagem, estado, tempo e consumo (RF035–RF037, RF040)', async () => {
    renderPage();
    const row = (await screen.findByText('fiado-api')).closest('tr')!;
    expect(within(row).getByText('APP-01')).toBeInTheDocument();
    expect(within(row).getByText('fiado/api:1.4.2')).toBeInTheDocument();
    expect(within(row).getByText('Em execução')).toBeInTheDocument();
    expect(within(row).getByText('Up 3 hours')).toBeInTheDocument();
    expect(within(row).getByText('5%')).toBeInTheDocument();
    expect(within(row).getByText('300 MB')).toBeInTheDocument();
  });

  it('só habilita ações compatíveis com o estado (RF039)', async () => {
    renderPage();
    const running = (await screen.findByText('fiado-api')).closest('tr')!;
    expect(within(running).getByRole('button', { name: /^iniciar fiado-api$/i })).toBeDisabled();
    expect(within(running).getByRole('button', { name: /parar fiado-api/i })).toBeEnabled();
    const stopped = screen.getByText('worker').closest('tr')!;
    expect(within(stopped).getByRole('button', { name: /^iniciar worker$/i })).toBeEnabled();
    expect(within(stopped).getByRole('button', { name: /parar worker/i })).toBeDisabled();
  });

  it('pede confirmação e envia a ação com chave de idempotência', async () => {
    const { run } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /reiniciar fiado-api/i }));
    expect(run).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: /confirmar/i }));

    await waitFor(() => expect(run).toHaveBeenCalledTimes(1));
    const [id, action, key] = run.mock.calls[0];
    expect([id, action]).toEqual(['c1', 'restart']);
    expect(key).toMatch(/.{8,}/);
    expect(await screen.findByText(/reiniciar enviado/i)).toBeInTheDocument();
  });

  it('esconde as ações para quem não tem docker.operate', async () => {
    renderPage({ canOperate: false });
    await screen.findByText('fiado-api');
    expect(screen.queryByRole('button', { name: /reiniciar fiado-api/i })).not.toBeInTheDocument();
  });

  it('recarrega quando o inventário muda e avisa o resultado da operação (RF010)', async () => {
    const { realtime, load } = renderPage();
    await screen.findByText('fiado-api');
    expect(load).toHaveBeenCalledTimes(1);

    realtime.emit('containersChanged', 's1');
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));

    realtime.emit('operationChanged', { id: 'op9', serverId: 's1', operationType: 'StopContainer', status: 'Failed',
      target: 'container/worker', requestedBy: 'x', createdAt: '', finishedAt: '', result: null, error: 'no such container' });
    expect(await screen.findByText(/falhou.*no such container/i)).toBeInTheDocument();
  });

  it('filtra por servidor (SDD §21.6)', async () => {
    renderPage();
    await screen.findByText('agent01');
    await userEvent.selectOptions(screen.getByLabelText('Servidor'), 's2');
    expect(screen.getByText('agent01')).toBeInTheDocument();
    expect(screen.queryByText('fiado-api')).not.toBeInTheDocument();
    await userEvent.selectOptions(screen.getByLabelText('Servidor'), '');
    expect(screen.getByText('fiado-api')).toBeInTheDocument();
  });

  it('remove só container parado, com confirmação (SDD §21.6)', async () => {
    const { run } = renderPage();
    const running = (await screen.findByText('fiado-api')).closest('tr')!;
    expect(within(running).getByRole('button', { name: /remover fiado-api/i })).toBeDisabled();
    const stopped = screen.getByText('worker').closest('tr')!;
    await userEvent.click(within(stopped).getByRole('button', { name: /remover worker/i }));
    expect(screen.getByText(/não pode ser desfeita/i)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar' }));
    expect(run).toHaveBeenCalledWith('c2', 'remove', expect.any(String));
  });
});
