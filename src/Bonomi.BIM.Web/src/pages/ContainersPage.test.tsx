import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { ContainersPage } from './ContainersPage';
import { buildTheme } from '../theme';
import type { Container, ContainerAction, DockerStack, Operation, OperationAccepted } from '../api/types';
import type { DockerTools } from './ContainersPage';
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

const looping: Container = {
  ...containers[0], restartCount: 12, restartsInWindow: 5, restartLoop: true, restartPolicy: 'always', composeProject: 'fiado',
  composeService: 'api', ports: '0.0.0.0:8080->80/tcp', networks: 'fiado_default', cpuLimit: 1.5, memoryLimitBytes: 512 * 1024 * 1024,
};

const stacks: DockerStack[] = [{ serverId: 's1', serverName: 'APP-01', project: 'fiado', state: 'Partial', containers: [looping, containers[1]] }];

const resources = JSON.stringify({
  volumes: [{ name: 'dados', driver: 'local', mountpoint: '/var/lib/docker/volumes/dados/_data', usedBy: ['fiado-api'] }],
  networks: [{ name: 'fiado_default', driver: 'bridge', scope: 'local', subnet: '172.20.0.0/16', containers: ['fiado-api', 'worker'] }],
});

function makeTools(results: Record<string, string> = {}) {
  const done = (id: string): Operation => ({ id, operationType: 'X', status: 'Succeeded', createdAt: '', result: results[id] ?? '', error: null });
  return {
    requestLogs: vi.fn((_id: string, _r: { tail: number; sinceMinutes: number | null }) =>
      Promise.resolve({ operationId: 'logs1', status: 'Pending', operationType: 'ContainerLogs', message: '' })),
    saveSettings: vi.fn((_id: string, _s: { cpus: number | null; memoryMb: number | null; restartPolicy: string | null }) =>
      Promise.resolve({ operationId: 'upd1', status: 'Pending', operationType: 'UpdateContainer', message: '' })),
    requestResources: vi.fn((_serverId: string) => Promise.resolve({ operationId: 'res1', status: 'Pending', operationType: 'ListDockerResources', message: '' })),
    listStacks: vi.fn(() => Promise.resolve(stacks)),
    stackAction: vi.fn((_s: string, _p: string, _a: string) => Promise.resolve([accepted])),
    getOperation: vi.fn((id: string) => Promise.resolve(done(id))),
  } satisfies DockerTools;
}

function renderPage(opts: { canOperate?: boolean; canReadLogs?: boolean; load?: () => Promise<Container[]>; tools?: DockerTools } = {}) {
  const realtime = createFakeRealtime();
  const run = vi.fn<Run>(() => Promise.resolve(accepted));
  const load = opts.load ?? vi.fn(() => Promise.resolve(containers));
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <ContainersPage loadContainers={load} runAction={run} canOperate={opts.canOperate ?? true} realtime={realtime}
        tools={opts.tools} canReadLogs={opts.canReadLogs ?? true} pollMs={0} />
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

  describe('sprint 14 (SDD §24)', () => {
    it('marca o container em loop de reinício e mostra Compose, portas e limites (RF041, RF042)', async () => {
      renderPage({ load: () => Promise.resolve([looping, containers[1]]), tools: makeTools() });
      const row = (await screen.findByText('fiado-api')).closest('tr')!;
      expect(within(row).getByText('Em loop')).toBeInTheDocument();
      expect(within(row).getByText(/5 reinícios em 10 min/)).toBeInTheDocument();
      expect(within(row).getByText('fiado / api')).toBeInTheDocument();
      expect(within(row).getByText('0.0.0.0:8080->80/tcp')).toBeInTheDocument();
      expect(within(row).getByText('1.5 CPU · 512 MB')).toBeInTheDocument();
    });

    it('mostra os logs pedidos ao agente e filtra pelo texto (RF038)', async () => {
      const tools = makeTools({ logs1: '2026-12-10T12:00:00Z iniciando\n[stderr] 2026-12-10T12:00:01Z erro: banco fora\n' });
      renderPage({ tools });
      await userEvent.click(await screen.findByRole('button', { name: 'Logs fiado-api' }));
      expect(tools.requestLogs).toHaveBeenCalledWith('c1', { tail: 200, sinceMinutes: null });
      expect(await screen.findByText(/erro: banco fora/)).toBeInTheDocument();
      await userEvent.type(screen.getByLabelText(/procurar/i), 'iniciando');
      expect(screen.queryByText(/erro: banco fora/)).not.toBeInTheDocument();
      await userEvent.selectOptions(screen.getByLabelText(/linhas/i), '2000');
      await userEvent.click(screen.getByRole('button', { name: 'Atualizar' }));
      expect(tools.requestLogs).toHaveBeenLastCalledWith('c1', { tail: 2000, sinceMinutes: null });
    });

    it('sem docker.logs não oferece os logs (D21)', async () => {
      renderPage({ tools: makeTools(), canReadLogs: false });
      await screen.findByText('fiado-api');
      expect(screen.queryByRole('button', { name: 'Logs fiado-api' })).not.toBeInTheDocument();
    });

    it('edita limites e política de reinício enviando só o que mudou (RF044)', async () => {
      const tools = makeTools();
      renderPage({ load: () => Promise.resolve([looping]), tools });
      await userEvent.click(await screen.findByRole('button', { name: 'Editar fiado-api' }));
      const cpus = screen.getByLabelText(/cpus/i);
      expect(cpus).toHaveValue(1.5);
      expect(screen.getByLabelText(/memória/i)).toHaveValue(512);
      await userEvent.clear(cpus);
      await userEvent.type(cpus, '2');
      await userEvent.selectOptions(screen.getByLabelText(/política de reinício/i), 'unless-stopped');
      await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
      expect(tools.saveSettings).toHaveBeenCalledWith('c1', { cpus: 2, memoryMb: null, restartPolicy: 'unless-stopped' });
    });

    it('lista as stacks do Compose e reinicia a stack com confirmação (RF043)', async () => {
      const tools = makeTools();
      renderPage({ tools });
      await userEvent.click(await screen.findByRole('tab', { name: 'Stacks' }));
      const row = (await screen.findByText('fiado')).closest('tr')!;
      expect(within(row).getByText('Parcial')).toBeInTheDocument();
      expect(within(row).getByText('2 containers')).toBeInTheDocument();
      await userEvent.click(within(row).getByRole('button', { name: 'Reiniciar stack fiado' }));
      await userEvent.click(screen.getByRole('button', { name: 'Confirmar' }));
      expect(tools.stackAction).toHaveBeenCalledWith('s1', 'fiado', 'restart');
    });

    it('mostra volumes e redes do servidor com quem usa cada um (RF039)', async () => {
      const tools = makeTools({ res1: resources });
      renderPage({ tools });
      await userEvent.click(await screen.findByRole('tab', { name: 'Volumes e redes' }));
      await userEvent.selectOptions(screen.getByLabelText(/servidor do docker/i), 's1');
      await userEvent.click(screen.getByRole('button', { name: 'Consultar' }));
      expect(tools.requestResources).toHaveBeenCalledWith('s1');
      const volume = (await screen.findByText('dados')).closest('tr')!;
      expect(within(volume).getByText('fiado-api')).toBeInTheDocument();
      const network = screen.getByText('fiado_default').closest('tr')!;
      expect(within(network).getByText('172.20.0.0/16')).toBeInTheDocument();
      expect(within(network).getByText('fiado-api, worker')).toBeInTheDocument();
    });
  });
});
