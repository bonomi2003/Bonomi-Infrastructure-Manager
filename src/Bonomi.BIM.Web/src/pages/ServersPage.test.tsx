import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { act } from 'react';
import { ServersPage, type ServersApi } from './ServersPage';
import { buildTheme } from '../theme';
import { createFakeRealtime } from '../api/realtime';
import type { CreateServer, EnvironmentInfo, ServerDetail } from '../api/types';

const env: EnvironmentInfo = { id: 'e1', projectId: 'p1', projectName: 'Fiado Digital', name: 'Produção', kind: 'Production', description: null, servers: 2, applications: 0 };

const server = (over: Partial<ServerDetail>): ServerDetail => ({
  id: 's1', name: 'SQL-01', hostname: 'sql01', privateIp: '10.8.0.11', publicIp: null, environmentId: 'e1', provider: 'Hetzner', datacenter: 'FSN1',
  purpose: 'SQL primário', operatingSystem: 'Ubuntu 24.04', cpuCount: 4, memoryBytes: 8 * 1024 ** 3, storageBytes: 160 * 1024 ** 3, status: 'Online',
  lastHeartbeatAt: '2026-12-10T11:00:00Z', agentId: 'a1', agentVersion: '1.0.0', agentRevoked: false,
  metrics: { cpuPercent: 12, memoryPercent: 40, diskPercent: 55, collectedAt: '2026-12-10T11:00:00Z' }, ...over,
});

const servers = [server({}), server({ id: 's2', name: 'SQL-03', status: 'Pending', agentId: null, agentVersion: null, lastHeartbeatAt: null, metrics: null })];

function renderPage(perms: { canWrite?: boolean; canRevoke?: boolean } = { canWrite: true, canRevoke: true }) {
  const realtime = createFakeRealtime();
  const api: ServersApi = {
    listServerDetails: vi.fn((_?: string | null) => Promise.resolve(servers)),
    registerServer: vi.fn((body: CreateServer) => Promise.resolve({
      server: server({ id: 's9', name: body.name, status: 'PendingEnrollment', agentId: null }), enrollmentToken: 'tok-123', enrollmentTokenExpiresAt: '2026-12-11T11:00:00Z', agentGatewayUrl: 'https://10.8.0.10:8443',
    })),
    getServerMetrics: vi.fn((_: string) => Promise.resolve([{ cpuPercent: 33, memoryPercent: 44, diskPercent: 55, collectedAt: '2026-12-10T11:00:00Z' }])),
    setMaintenance: vi.fn((_: string, _e: boolean) => Promise.resolve()),
    revokeAgent: vi.fn((_: string, _r: string) => Promise.resolve()),
    updateServer: vi.fn((id: string, body: CreateServer) => Promise.resolve(server({ id, ...body, hostname: body.hostname ?? 'x' }))),
    removeServer: vi.fn((_: string, _r: string) => Promise.resolve()),
  };
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <ServersPage api={api} environments={[env]} environmentId="e1" canWrite={!!perms.canWrite} canRevoke={!!perms.canRevoke} realtime={realtime} />
    </ThemeProvider>,
  );
  return { api, realtime };
}

describe('ServersPage', () => {
  it('lista os servidores do ambiente com situação e agente', async () => {
    const { api } = renderPage();
    const table = await screen.findByRole('table', { name: 'servidores' });
    expect(api.listServerDetails).toHaveBeenCalledWith('e1');
    expect(within(table).getByText('SQL-01')).toBeInTheDocument();
    expect(within(table).getByText('Aguardando registro')).toBeInTheDocument();
    expect(within(table).getByText('1.0.0')).toBeInTheDocument();
  });

  it('cadastra um servidor e mostra o comando de instalação do Windows, do Linux e as variáveis', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Novo servidor' }));
    await userEvent.type(screen.getByLabelText(/^Nome/), 'APP-01');
    await userEvent.type(screen.getByLabelText(/IP privado/), '10.8.0.30');
    await userEvent.click(screen.getByRole('button', { name: 'Cadastrar' }));

    await waitFor(() => expect(api.registerServer).toHaveBeenCalled());
    const body = vi.mocked(api.registerServer).mock.calls[0][0];
    expect(body).toMatchObject({ name: 'APP-01', privateIp: '10.8.0.30', environmentId: 'e1' });
    const command = await screen.findByTestId('install-command');
    expect(command.textContent).toContain('/agent/install.ps1');
    expect(command.textContent).toContain("-Grpc 'https://10.8.0.10:8443' -ServerId 's9' -Token 'tok-123'");
    expect(command.textContent).not.toContain('-SqlServer');
    await userEvent.click(screen.getByRole('checkbox', { name: /Servidor com SQL Server/ }));
    expect(screen.getByTestId('install-command').textContent).toContain("-Token 'tok-123' -SqlServer");
    await userEvent.click(screen.getByRole('tab', { name: 'Linux' }));
    expect(screen.getByTestId('install-command').textContent).toContain("| sudo sh -s -- --bim");
    await userEvent.click(screen.getByRole('tab', { name: 'Manual' }));
    expect(screen.getByText(/Agent__EnrollmentToken=tok-123/)).toBeInTheDocument();
    expect(screen.getByText(/Agent__ServerId=s9/)).toBeInTheDocument();
  });

  it('abre o detalhe com as métricas recentes', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    expect(await screen.findByText('Ubuntu 24.04')).toBeInTheDocument();
    expect(api.getServerMetrics).toHaveBeenCalledWith('s1');
    expect(await screen.findByText('33%')).toBeInTheDocument();
  });

  it('liga a manutenção e revoga o agente com motivo', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Entrar em manutenção' }));
    expect(api.setMaintenance).toHaveBeenCalledWith('s1', true);

    await userEvent.click(screen.getByRole('button', { name: 'Revogar agente' }));
    await userEvent.type(screen.getByLabelText('Motivo'), 'servidor desativado');
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar revogação' }));
    expect(api.revokeAgent).toHaveBeenCalledWith('a1', 'servidor desativado');
  });

  it('sem permissão não mostra cadastro, manutenção nem revogação', async () => {
    renderPage({});
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    expect(screen.queryByRole('button', { name: 'Novo servidor' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Entrar em manutenção' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Revogar agente' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Editar' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Remover servidor' })).not.toBeInTheDocument();
  });

  it('edita os dados do servidor', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Editar' }));
    const ip = screen.getByLabelText(/IP privado/);
    await userEvent.clear(ip);
    await userEvent.type(ip, '10.8.0.99');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    await waitFor(() => expect(api.updateServer).toHaveBeenCalled());
    const [id, body] = vi.mocked(api.updateServer).mock.calls[0];
    expect(id).toBe('s1');
    expect(body).toMatchObject({ name: 'SQL-01', privateIp: '10.8.0.99', environmentId: 'e1', purpose: 'SQL primário' });
  });

  it('remove o servidor só com motivo e confirmação', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Remover servidor' }));
    const confirm = screen.getByRole('button', { name: 'Confirmar remoção' });
    expect(confirm).toBeDisabled();
    await userEvent.type(screen.getByLabelText('Motivo da remoção'), 'desativado');
    await userEvent.click(confirm);
    expect(api.removeServer).toHaveBeenCalledWith('s1', 'desativado');
  });

  it('mostra o motivo quando a remoção é bloqueada', async () => {
    const { api } = renderPage();
    vi.mocked(api.removeServer).mockRejectedValueOnce(new Error('Servidor está no grupo de sincronização LabDb.'));
    await userEvent.click(await screen.findByRole('button', { name: 'Detalhes de SQL-01' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Remover servidor' }));
    await userEvent.type(screen.getByLabelText('Motivo da remoção'), 'desativado');
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar remoção' }));
    expect(await screen.findByText(/grupo de sincronização LabDb/)).toBeInTheDocument();
  });

  it('recarrega quando um servidor muda', async () => {
    const { api, realtime } = renderPage();
    await screen.findByRole('table', { name: 'servidores' });
    act(() => realtime.emit('serverChanged', {}));
    await waitFor(() => expect(api.listServerDetails).toHaveBeenCalledTimes(2));
  });
});
