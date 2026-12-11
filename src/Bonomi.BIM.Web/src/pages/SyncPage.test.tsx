import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { act } from 'react';
import { SyncPage } from './SyncPage';
import { buildTheme } from '../theme';
import type { CreateSyncGroup, Database, Replica, ServerSummary, SyncGroup, SyncOperation, SyncSecondary } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const replica = (extra: Partial<Replica> = {}): Replica => ({
  memberId: 'm2', serverId: 's2', serverName: 'SQL-02', shippingPath: '\\\\SQL-02\\bim-inbox', databaseName: 'FiadoDigital',
  state: 'Healthy', sqlState: 'RESTORING', lagSeconds: 12, recoveryPoint: '2026-12-09T14:40:30Z', pendingFiles: 0,
  restoredLsn: '46000000123456700001', blockReason: null, lastError: null, reportedAt: '2026-12-09T14:40:42Z', ...extra,
});

const group = (extra: Partial<SyncGroup> = {}): SyncGroup => ({
  id: 'g1', name: 'SQL-FIADO-01', primaryServerId: 's1', primaryServerName: 'SQL-01', databases: ['FiadoDigital'], state: 'Healthy',
  isPaused: false, synchronizationIntervalSeconds: 30, warningLagSeconds: 120, criticalLagSeconds: 600, maxLagSeconds: 12,
  lastSuccessfulRestoreAt: '2026-12-09T14:40:30Z', replicas: [replica()], createdAt: '2026-12-09T14:00:00Z', ...extra,
});

const operations: SyncOperation[] = [
  { id: 'o1', memberId: 'm2', serverName: 'SQL-02', databaseName: 'FiadoDigital', type: 'Restore', fileName: 'FiadoDigital_LOG_2.trn',
    firstLsn: '100', lastLsn: '200', succeeded: true, message: null, occurredAt: '2026-12-09T14:40:42Z' },
  { id: 'o2', memberId: 'm2', serverName: 'SQL-02', databaseName: 'FiadoDigital', type: 'Rejected', fileName: 'FiadoDigital_LOG_1.trn',
    firstLsn: null, lastLsn: null, succeeded: false, message: 'SHA-256 divergente', occurredAt: '2026-12-09T14:40:12Z' },
];

const servers: ServerSummary[] = [
  { id: 's1', name: 'SQL-01', status: 'Online' }, { id: 's2', name: 'SQL-02', status: 'Online' },
  { id: 's4', name: 'SRV-4', status: 'Online', privateIp: '10.8.0.14' },
];

const db = (name: string, recoveryModel = 'Full'): Database => ({
  id: name, serverId: 's1', serverName: 'SQL-01', instanceName: 'MSSQLSERVER', name, version: '16.0', edition: 'Express', isExpress: true,
  state: 'ONLINE', recoveryModel, dataSizeBytes: 1, logSizeBytes: 1, logUsedBytes: null, activeConnections: 0, expressLimitStatus: 'Ok',
  expressUsagePercent: 0, backupChain: { state: 'Healthy', recoveryPoint: null, brokenAfterLsn: null, logsSinceFull: 0, lastFullAt: null, lastLogAt: null },
  reportedAt: '2026-12-09T14:00:00Z',
});

function renderPage({ groups = [group()], canManage = true }: { groups?: SyncGroup[]; canManage?: boolean } = {}) {
  const realtime = createFakeRealtime();
  let current = groups;
  const loadGroups = vi.fn(() => Promise.resolve(current));
  const setGroups = (g: SyncGroup[]) => { current = g; };
  const loadOperations = vi.fn((_: string) => Promise.resolve(operations));
  const pause = vi.fn((_: string) => { current = [group({ isPaused: true, state: 'Paused' })]; return Promise.resolve(current[0]); });
  const resume = vi.fn((_: string) => Promise.resolve(group()));
  const loadServers = vi.fn(() => Promise.resolve(servers));
  const loadDatabases = vi.fn((_: string) => Promise.resolve([db('FiadoDigital'), db('Relatorios'), db('Simples', 'Simple')]));
  const createGroup = vi.fn((_: CreateSyncGroup) => Promise.resolve(group()));
  const changeShippingPath = vi.fn((_g: string, _m: string, _p: string, _a: string | null) => Promise.resolve(group()));
  const removeGroup = vi.fn((_g: string, _r: string) => Promise.resolve());
  const addSecondary = vi.fn((_g: string, _b: SyncSecondary) => Promise.resolve(group()));
  const folders = {
    browseFolders: vi.fn((_: string) => Promise.resolve({ operationId: 'op1', status: 'Pending', operationType: 'BrowseFolders', message: '' })),
    testShippingPath: vi.fn((_: string, _p: string) => Promise.resolve({ operationId: 'op2', status: 'Pending', operationType: 'TestShippingPath', message: '' })),
    getOperation: vi.fn((id: string) => Promise.resolve({ id, operationType: 'X', status: 'Succeeded', createdAt: '', result: null, error: null })),
  };
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <SyncPage loadGroups={loadGroups} loadOperations={loadOperations} pause={pause} resume={resume} canManage={canManage}
        loadServers={loadServers} loadDatabases={loadDatabases} createGroup={createGroup} realtime={realtime}
        changeShippingPath={changeShippingPath} removeGroup={removeGroup} folders={folders} addSecondary={addSecondary} />
    </ThemeProvider>,
  );
  return { realtime, loadGroups, setGroups, loadOperations, pause, resume, createGroup, loadDatabases, changeShippingPath, removeGroup, folders, addSecondary };
}

describe('SyncPage', () => {
  it('adiciona um secundário a um grupo existente, direto pelo túnel (SDD §35)', async () => {
    const user = userEvent.setup();
    const { addSecondary } = renderPage();
    await user.click(await screen.findByRole('button', { name: 'Adicionar secundário a SQL-FIADO-01' }));
    const dialog = await screen.findByRole('dialog');
    const select = within(dialog).getByLabelText(/Servidor/);
    // Primário e secundário atual não aparecem.
    expect(within(select).queryByText('SQL-01')).not.toBeInTheDocument();
    expect(within(select).queryByText('SQL-02')).not.toBeInTheDocument();
    await user.selectOptions(select, 's4');
    expect(within(dialog).getByLabelText(/Endereço do agente/)).toHaveValue('10.8.0.14:8444');
    await user.click(within(dialog).getByRole('button', { name: 'Adicionar' }));
    await waitFor(() => expect(addSecondary).toHaveBeenCalledWith('g1', { serverId: 's4', shippingPath: '', agentEndpoint: '10.8.0.14:8444' }));
    expect(await screen.findByText(/SRV-4 entra como secundário/)).toBeInTheDocument();
  });

  it('não mostra "Adicionar secundário" sem permissão', async () => {
    renderPage({ canManage: false });
    await screen.findByText('SQL-FIADO-01');
    expect(screen.queryByRole('button', { name: /Adicionar secundário/ })).not.toBeInTheDocument();
  });

  it('mostra o grupo com estado, papéis, atraso, pendências e frequência (seção 7.5)', async () => {
    renderPage();
    const card = (await screen.findByText('SQL-FIADO-01')).closest('[data-testid="sync-group"]') as HTMLElement;
    expect(within(card).getAllByText('Saudável').length).toBeGreaterThan(0);
    expect(within(card).getByText('SQL-01')).toBeInTheDocument();
    expect(within(card).getAllByText('SQL-02').length).toBeGreaterThan(0);
    expect(within(card).getByTestId('kpi-lag')).toHaveTextContent('12 s');
    expect(within(card).getByTestId('kpi-pending')).toHaveTextContent('0');
    expect(within(card).getByTestId('kpi-interval')).toHaveTextContent('30 s');
    const row = within(card).getByRole('row', { name: /FiadoDigital/ });
    expect(within(row).getByText('RESTORING')).toBeInTheDocument();
    expect(within(row).getByText('46000000123456700001')).toBeInTheDocument();
  });

  it('explica o bloqueio de uma réplica crítica (CT009)', async () => {
    renderPage({ groups: [group({ state: 'Critical', replicas: [replica({ state: 'Critical', blockReason: 'MissingLog', pendingFiles: 3 })] })] });
    expect(await screen.findByText(/log ausente/i)).toBeInTheDocument();
    expect(screen.getAllByText('Crítica').length).toBeGreaterThan(0);
  });

  it('pausa e mostra a opção de retomar (RF092)', async () => {
    const { pause } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /pausar sql-fiado-01/i }));
    expect(pause).toHaveBeenCalledWith('g1');
    expect(await screen.findByRole('button', { name: /retomar sql-fiado-01/i })).toBeInTheDocument();
  });

  it('esconde as ações para quem não tem sync.manage', async () => {
    renderPage({ canManage: false });
    await screen.findByText('SQL-FIADO-01');
    expect(screen.queryByRole('button', { name: /pausar/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /novo grupo/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /editar/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /excluir/i })).not.toBeInTheDocument();
  });

  it('mostra o histórico de operações (RF094)', async () => {
    const { loadOperations } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /histórico de sql-fiado-01/i }));
    const table = await screen.findByRole('table', { name: 'operações' });
    expect(loadOperations).toHaveBeenCalledWith('g1');
    expect(within(table).getByText('Restauração do log')).toBeInTheDocument();
    expect(within(table).getByText('Arquivo rejeitado')).toBeInTheDocument();
    expect(within(table).getByText('SHA-256 divergente')).toBeInTheDocument();
  });

  it('cadastra um grupo só com bancos FULL do primário (RF079–RF081)', async () => {
    const { createGroup, loadDatabases } = renderPage({ groups: [] });
    await userEvent.click(await screen.findByRole('button', { name: /novo grupo/i }));
    await userEvent.type(screen.getByLabelText(/nome do grupo/i), 'SQL-FIADO-01');
    await userEvent.selectOptions(screen.getByLabelText(/servidor primário/i), 's1');
    await waitFor(() => expect(loadDatabases).toHaveBeenCalledWith('s1'));
    expect(await screen.findByRole('checkbox', { name: 'FiadoDigital' })).toBeInTheDocument();
    expect(screen.queryByRole('checkbox', { name: 'Simples' })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('checkbox', { name: 'FiadoDigital' }));
    await userEvent.selectOptions(screen.getByLabelText(/servidor secundário/i), 's2');
    await userEvent.type(screen.getByLabelText(/pasta de entrega/i), '/mnt/sql02-inbox');
    await userEvent.click(screen.getByRole('button', { name: /^criar$/i }));

    expect(createGroup).toHaveBeenCalledWith({
      name: 'SQL-FIADO-01', primaryServerId: 's1', databases: ['FiadoDigital'],
      secondaries: [{ serverId: 's2', shippingPath: '/mnt/sql02-inbox' }],
      synchronizationIntervalSeconds: 30, warningLagSeconds: 120, criticalLagSeconds: 600,
    });
  });

  it('no cadastro, procura e testa a pasta pelo agente do primário (SDD §21.5)', async () => {
    const { folders } = renderPage({ groups: [] });
    await userEvent.click(await screen.findByRole('button', { name: /novo grupo/i }));
    expect(screen.getByRole('button', { name: 'Procurar' })).toBeDisabled();
    await userEvent.selectOptions(screen.getByLabelText(/servidor primário/i), 's1');
    await userEvent.click(screen.getByRole('button', { name: 'Procurar' }));
    expect(folders.browseFolders).toHaveBeenCalledWith('s1');
  });

  it('corrige a pasta de entrega de um grupo existente (SDD §21.4)', async () => {
    const members = [
      { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Primary', sqlEndpoint: null, shippingPath: null },
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary', sqlEndpoint: null, shippingPath: '\\\\SQL-02\\bim-inbox' },
    ];
    const { changeShippingPath } = renderPage({ groups: [group({ members })] });
    await userEvent.click(await screen.findByRole('button', { name: 'Editar SQL-FIADO-01' }));
    const field = screen.getByLabelText(/pasta de entrega para SQL-02/i);
    expect(field).toHaveValue('\\\\SQL-02\\bim-inbox');
    await userEvent.clear(field);
    await userEvent.type(field, '/ship/sql02');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(changeShippingPath).toHaveBeenCalledWith('g1', 'm2', '/ship/sql02', null);
  });

  it('cadastra um grupo com envio direto entre agentes, sem pasta (SDD §23)', async () => {
    const { createGroup } = renderPage({ groups: [] });
    await userEvent.click(await screen.findByRole('button', { name: /novo grupo/i }));
    await userEvent.type(screen.getByLabelText(/nome do grupo/i), 'LAB');
    await userEvent.selectOptions(screen.getByLabelText(/servidor primário/i), 's1');
    await userEvent.click(await screen.findByRole('checkbox', { name: 'FiadoDigital' }));
    await userEvent.selectOptions(screen.getByLabelText(/servidor secundário/i), 's2');
    await userEvent.selectOptions(screen.getByLabelText(/forma de envio/i), 'direct');
    expect(screen.queryByLabelText(/pasta de entrega/i)).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^criar$/i })).toBeDisabled();
    await userEvent.type(screen.getByLabelText(/endereço do agente/i), 'agent02:8444');
    await userEvent.click(screen.getByRole('button', { name: /^criar$/i }));

    expect(createGroup).toHaveBeenCalledWith(expect.objectContaining({
      secondaries: [{ serverId: 's2', shippingPath: '', agentEndpoint: 'agent02:8444' }],
    }));
  });

  it('troca um secundário para envio direto e mostra o modo na lista (SDD §23)', async () => {
    const members = [
      { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Primary', sqlEndpoint: null, shippingPath: null },
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary', sqlEndpoint: null, shippingPath: '/ship/sql02' },
    ];
    const { changeShippingPath } = renderPage({ groups: [group({ members })] });
    await userEvent.click(await screen.findByRole('button', { name: 'Editar SQL-FIADO-01' }));
    await userEvent.selectOptions(screen.getByLabelText(/forma de envio para SQL-02/i), 'direct');
    await userEvent.type(screen.getByLabelText(/endereço do agente de SQL-02/i), 'agent02:8444');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(changeShippingPath).toHaveBeenCalledWith('g1', 'm2', '', 'agent02:8444');
  });

  it('mostra que a réplica recebe direto do agente', async () => {
    renderPage({ groups: [group({ replicas: [replica({ shippingPath: '' })], members: [
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary', sqlEndpoint: null, shippingPath: null, agentEndpoint: 'agent02:8444' },
    ] })] });
    expect(await screen.findByText(/direto: agent02:8444/i)).toBeInTheDocument();
  });

  it('exclui o grupo com motivo (SDD §21.4)', async () => {
    const { removeGroup } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Excluir SQL-FIADO-01' }));
    const confirm = screen.getByRole('button', { name: 'Excluir grupo' });
    expect(confirm).toBeDisabled();
    await userEvent.type(screen.getByLabelText(/motivo da exclusão/i), 'pasta errada');
    await userEvent.click(confirm);
    expect(removeGroup).toHaveBeenCalledWith('g1', 'pasta errada');
  });

  it('atualiza ao receber syncChanged (RF010)', async () => {
    const { realtime, loadGroups, setGroups } = renderPage();
    await screen.findByText('SQL-FIADO-01');
    setGroups([group({ maxLagSeconds: 45, replicas: [replica({ lagSeconds: 45 })] })]);
    act(() => realtime.emit('syncChanged', 'g1'));
    await waitFor(() => expect(screen.getByTestId('kpi-lag')).toHaveTextContent('45 s'));
    expect(loadGroups).toHaveBeenCalledTimes(2);
  });

  it('sem grupos, convida a cadastrar', async () => {
    renderPage({ groups: [] });
    expect(await screen.findByText(/nenhum grupo de sincronização/i)).toBeInTheDocument();
  });
});
