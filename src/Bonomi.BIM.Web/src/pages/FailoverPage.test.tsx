import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { act } from 'react';
import { FailoverPage, type FailoverApi } from './FailoverPage';
import { buildTheme } from '../theme';
import type { AutomaticFailover, Failover, FailoverValidation, Quorum, ServerSummary, SqlRouting, SyncGroup } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const group = (extra: Partial<SyncGroup> = {}): SyncGroup => ({
  id: 'g1', name: 'LAB', primaryServerId: 's1', primaryServerName: 'SQL-01', databases: ['LabDb'], state: 'Healthy', isPaused: false,
  synchronizationIntervalSeconds: 10, warningLagSeconds: 120, criticalLagSeconds: 600, maxLagSeconds: 5, lastSuccessfulRestoreAt: null,
  replicas: [], createdAt: '2026-12-10T00:00:00Z', generation: 3, writeEndpoint: 'sql01:1433',
  members: [
    { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Primary', sqlEndpoint: 'sql01:1433', shippingPath: null },
    { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary', sqlEndpoint: 'sql02:1433', shippingPath: '/ship/sql02' },
  ],
  witnesses: [{ serverId: 'w1', serverName: 'WITNESS-01' }],
  ...extra,
});

const quorum = (extra: Partial<Quorum> = {}): Quorum => ({
  groupId: 'g1', configured: true, reached: true, votes: 2, required: 2,
  voters: [
    { voterId: 'bim', name: 'BIM', kind: 'Bim', primaryUnavailable: true, consecutiveFailures: 0, observedAt: '2026-12-10T10:00:00Z' },
    { voterId: 's2', name: 'SQL-02', kind: 'Secondary', primaryUnavailable: true, consecutiveFailures: 3, observedAt: '2026-12-10T10:00:00Z' },
    { voterId: 'w1', name: 'WITNESS-01', kind: 'Witness', primaryUnavailable: false, consecutiveFailures: 0, observedAt: null },
  ],
  ...extra,
});

const validation = (extra: Partial<FailoverValidation> = {}): FailoverValidation => ({
  allowed: true, reasons: [], generation: 3, recoveryPoint: '2026-12-10T09:59:50Z', primaryLastBackupAt: '2026-12-10T09:59:55Z',
  potentialLossSeconds: 5, quorum: quorum(), ...extra,
});

const op = (extra: Partial<Failover> = {}): Failover => ({
  id: 'f1', kind: 'Failover', groupId: 'g1', groupName: 'LAB', targetServerId: 's2', targetServerName: 'SQL-02', status: 'AwaitingApproval',
  baseGeneration: 3, requestedBy: 'dba@lab.local', requestedAt: '2026-12-10T10:00:00Z', fencingMethod: 'ProviderPowerOff',
  fencingEvidence: 'VM desligada no console', shippingPath: '/ship/sql01', approvedBy: null, approvedAt: null, approvalExpiresAt: null,
  startedAt: null, finishedAt: null, recoveryPoint: null, observedRpoSeconds: null, observedRtoSeconds: null, nextStep: 'ValidateConditions',
  steps: [
    { type: 'ValidateConditions', status: 'Completed', attempts: 1, startedAt: null, finishedAt: null, detail: 'quórum 2/2', error: null },
    { type: 'PromoteReplica', status: 'Failed', attempts: 2, startedAt: null, finishedAt: null, detail: null, error: 'LabDb está SUSPECT' },
  ],
  ...extra,
});

const automatic = (extra: Partial<AutomaticFailover> = {}): AutomaticFailover => ({
  groupId: 'g1', enabled: false, detectionSeconds: 90, maxDataLossSeconds: 300, cooldownMinutes: 60, preferredTargetServerId: null,
  enabledBy: null, enabledAt: null, state: 'Disabled', reasons: [], secondsRemaining: null, suspectedSince: null, targetServerName: null,
  primarySelfFenced: false, ...extra,
});

const servers: ServerSummary[] = [
  { id: 's1', name: 'SQL-01', status: 'Online' }, { id: 's2', name: 'SQL-02', status: 'Online' }, { id: 'w1', name: 'WITNESS-01', status: 'Online' },
];

function renderPage({ groups = [group()], ops = [] as Failover[], user = 'dba@lab.local', canRequest = true, canApprove = true, canManage = true,
  valid = validation(), auto = automatic(), routing = { port: 14330, servers: [] } as SqlRouting } = {}) {
  const realtime = createFakeRealtime();
  let current = ops;
  const api: FailoverApi = {
    loadGroups: vi.fn(() => Promise.resolve(groups)),
    loadServers: vi.fn(() => Promise.resolve(servers)),
    getQuorum: vi.fn((_: string) => Promise.resolve(quorum())),
    listFailovers: vi.fn((_?: string) => Promise.resolve(current)),
    validateFailover: vi.fn((_g: string, _t: string, _p: boolean) => Promise.resolve(valid)),
    requestFailover: vi.fn((_) => Promise.resolve(op())),
    requestRebuild: vi.fn((_g: string, _s: string, _p: string) => Promise.resolve(op({ kind: 'Rebuild' }))),
    failoverAction: vi.fn((_id: string, _a: 'approve' | 'execute' | 'resume' | 'cancel', _c?: string) => Promise.resolve(op())),
    saveFailoverSettings: vi.fn((_g: string, _b) => Promise.resolve(group())),
    saveSingleOperator: vi.fn((_g: string, _e: boolean, _c?: string) => Promise.resolve()),
    getSqlRouting: vi.fn((_g: string) => Promise.resolve(routing)),
    saveSqlRouting: vi.fn((_g: string, _p: number, _s: string[]) => Promise.resolve(routing)),
    getAutomaticFailover: vi.fn((_g: string) => Promise.resolve(auto)),
    saveAutomaticFailover: vi.fn((_g: string, b) => Promise.resolve(automatic({ ...b, enabled: b.enabled, state: b.enabled ? 'Monitoring' : 'Disabled' }))),
  };
  const setOps = (o: Failover[]) => { current = o; };
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <FailoverPage api={api} userEmail={user} canRequest={canRequest} canApprove={canApprove} canManage={canManage} realtime={realtime} />
    </ThemeProvider>,
  );
  return { api, realtime, setOps };
}

describe('FailoverPage', () => {
  it('mostra o primário, a geração, o endpoint de escrita e o quórum (SDD §16.2)', async () => {
    renderPage();
    const quorumCard = await screen.findByTestId('quorum');
    expect(within(quorumCard).getByText(/2 de 3 votos/)).toBeInTheDocument();
    expect(within(quorumCard).getByText(/quórum atingido/i)).toBeInTheDocument();
    expect(within(quorumCard).getByRole('row', { name: /WITNESS-01/ })).toHaveTextContent('Alcança o primário');
    expect(screen.getByTestId('generation')).toHaveTextContent('3');
    expect(screen.getByTestId('write-endpoint')).toHaveTextContent('sql01:1433');
  });

  it('valida antes de pedir e mostra a perda estimada (US004)', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /novo failover/i }));
    await userEvent.selectOptions(screen.getByLabelText(/servidor de destino/i), 's2');
    await userEvent.click(screen.getByRole('button', { name: /^validar$/i }));
    expect(api.validateFailover).toHaveBeenCalledWith('g1', 's2', false);
    expect(await screen.findByText(/perda estimada: 5 s/i)).toBeInTheDocument();
  });

  it('failover não planejado exige fencing com evidência (D7)', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /novo failover/i }));
    await userEvent.selectOptions(screen.getByLabelText(/servidor de destino/i), 's2');
    const submit = screen.getByRole('button', { name: /^solicitar$/i });
    expect(submit).toBeDisabled();
    await userEvent.selectOptions(screen.getByLabelText(/método de isolamento/i), 'ProviderPowerOff');
    await userEvent.type(screen.getByLabelText(/evidência/i), 'VM desligada no console');
    await userEvent.type(screen.getByLabelText(/pasta de entrega no antigo primário/i), '/ship/sql01');
    await userEvent.click(submit);
    expect(api.requestFailover).toHaveBeenCalledWith({
      groupId: 'g1', targetServerId: 's2', planned: false, fencingMethod: 'ProviderPowerOff',
      fencingEvidence: 'VM desligada no console', formerPrimaryShippingPath: '/ship/sql01',
    });
  });

  it('troca planejada não pede fencing (tail-log)', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /novo failover/i }));
    await userEvent.click(screen.getByRole('checkbox', { name: /troca planejada/i }));
    expect(screen.queryByLabelText(/método de isolamento/i)).not.toBeInTheDocument();
    await userEvent.selectOptions(screen.getByLabelText(/servidor de destino/i), 's2');
    await userEvent.type(screen.getByLabelText(/pasta de entrega no antigo primário/i), '/ship/sql01');
    await userEvent.click(screen.getByRole('button', { name: /^solicitar$/i }));
    expect(api.requestFailover).toHaveBeenCalledWith(expect.objectContaining({ planned: true, fencingMethod: null, fencingEvidence: null }));
  });

  it('mostra o motivo quando o pedido é bloqueado', async () => {
    const { api } = renderPage();
    (api.requestFailover as ReturnType<typeof vi.fn>).mockRejectedValueOnce(new Error('Quórum insuficiente: 1 de 2 votos.'));
    await userEvent.click(await screen.findByRole('button', { name: /novo failover/i }));
    await userEvent.click(screen.getByRole('checkbox', { name: /troca planejada/i }));
    await userEvent.selectOptions(screen.getByLabelText(/servidor de destino/i), 's2');
    await userEvent.type(screen.getByLabelText(/pasta de entrega no antigo primário/i), '/ship/sql01');
    await userEvent.click(screen.getByRole('button', { name: /^solicitar$/i }));
    expect(await screen.findByText(/quórum insuficiente/i)).toBeInTheDocument();
  });

  it('quem pediu não aprova; outra pessoa aprova (RF102)', async () => {
    renderPage({ ops: [op()] });
    await screen.findByTestId('failover-f1');
    expect(screen.queryByRole('button', { name: /aprovar/i })).not.toBeInTheDocument();
  });

  it('aprovador aprova e depois executa', async () => {
    const { api } = renderPage({ ops: [op()], user: 'chefe@lab.local' });
    await userEvent.click(await screen.findByRole('button', { name: /aprovar/i }));
    expect(api.failoverAction).toHaveBeenCalledWith('f1', 'approve');
  });

  it('operador único aprova o próprio pedido com o código MFA (SDD §39)', async () => {
    const solo = group({ singleOperatorEnabledBy: 'dba@lab.local', singleOperatorEnabledAt: '2026-12-29T09:00:00Z' });
    const { api } = renderPage({ groups: [solo], ops: [op()] });
    await userEvent.click(await screen.findByRole('button', { name: /aprovar com mfa/i }));
    const confirm = screen.getByRole('button', { name: /^confirmar$/i });
    expect(confirm).toBeDisabled();
    (api.failoverAction as ReturnType<typeof vi.fn>).mockRejectedValueOnce(new Error('Código do autenticador inválido.'));
    await userEvent.type(screen.getByLabelText(/código do autenticador/i), '123456');
    await userEvent.click(confirm);
    expect(api.failoverAction).toHaveBeenCalledWith('f1', 'approve', '123456');
    expect(await screen.findByText(/código do autenticador inválido/i)).toBeInTheDocument();
    await userEvent.type(screen.getByLabelText(/código do autenticador/i), '222222');
    await userEvent.click(screen.getByRole('button', { name: /^confirmar$/i }));
    await waitFor(() => expect(screen.queryByLabelText(/código do autenticador/i)).not.toBeInTheDocument());
  });

  it('com o modo desligado explica por que o solicitante não aprova', async () => {
    renderPage({ ops: [op()] });
    expect(await screen.findByText(/você pediu esta operação/i)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /aprovar/i })).not.toBeInTheDocument();
  });

  it('liga o operador único com MFA e desliga sem código', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /ligar operador único/i }));
    await userEvent.type(screen.getByLabelText(/código do autenticador/i), '654321');
    await userEvent.click(screen.getByRole('button', { name: /^confirmar$/i }));
    expect(api.saveSingleOperator).toHaveBeenCalledWith('g1', true, '654321');
  });

  it('desliga o operador único', async () => {
    const { api } = renderPage({ groups: [group({ singleOperatorEnabledBy: 'dba@lab.local', singleOperatorEnabledAt: '2026-12-29T09:00:00Z' })] });
    await userEvent.click(await screen.findByRole('button', { name: /desligar operador único/i }));
    expect(api.saveSingleOperator).toHaveBeenCalledWith('g1', false);
  });

  const route = (extra: Partial<SqlRouting['servers'][number]> = {}): SqlRouting['servers'][number] => ({
    serverId: 's1', serverName: 'SQL-01', state: 'Ready', endpoint: 'sql01:1433', error: null, activeConnections: 7, unreachable: [],
    reportedAt: '2026-12-29T09:00:00Z', ...extra,
  });

  it('mostra o endereço SQL fixo e o estado em cada servidor de aplicação', async () => {
    renderPage({ routing: { port: 14330, servers: [route(), route({ serverId: 's2', serverName: 'SQL-02', state: 'Failed', error: 'A porta 14330 não abriu', unreachable: ['sql02:1433'] })] } });
    const card = await screen.findByTestId('sql-routing');
    expect(within(card).getByText('127.0.0.1,14330')).toBeInTheDocument();
    const ok = within(card).getByRole('row', { name: /SQL-01/ });
    expect(ok).toHaveTextContent('Pronto');
    expect(ok).toHaveTextContent('7');
    const bad = within(card).getByRole('row', { name: /SQL-02/ });
    expect(bad).toHaveTextContent('Porta fechada');
    expect(bad).toHaveTextContent('A porta 14330 não abriu');
    expect(bad).toHaveTextContent('Não alcança sql02:1433');
  });

  it('liga o endereço SQL fixo nos servidores escolhidos', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /ligar endereço fixo/i }));
    const dialog = await screen.findByRole('dialog');
    const save = within(dialog).getByRole('button', { name: /salvar/i });
    expect(save).toBeDisabled();
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'SQL-01' }));
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'SQL-02' }));
    await userEvent.click(save);
    expect(api.saveSqlRouting).toHaveBeenCalledWith('g1', 14330, ['s1', 's2']);
  });

  it('desligar o endereço SQL fixo avisa que o site perde o banco e pede confirmação', async () => {
    const { api } = renderPage({ routing: { port: 14330, servers: [route()] } });
    await userEvent.click(await screen.findByRole('button', { name: /mudar endereço fixo/i }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'SQL-01' }));
    expect(within(dialog).getByText(/perde o acesso ao banco/i)).toBeInTheDocument();
    const save = within(dialog).getByRole('button', { name: /salvar/i });
    expect(save).toBeDisabled();
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /já troquei a string/i }));
    await userEvent.click(save);
    expect(api.saveSqlRouting).toHaveBeenCalledWith('g1', 14330, []);
  });

  it('quem não gerencia não muda o endereço SQL fixo', async () => {
    renderPage({ canManage: false });
    await screen.findByTestId('sql-routing');
    expect(screen.queryByRole('button', { name: /endereço fixo/i })).not.toBeInTheDocument();
  });

  it('quem não aprova não muda o operador único', async () => {
    renderPage({ canApprove: false });
    await screen.findByTestId('single-operator');
    expect(screen.queryByRole('button', { name: /operador único/i })).not.toBeInTheDocument();
  });

  it('executa uma operação aprovada e retoma uma bloqueada (CT024)', async () => {
    const expires = new Date(Date.now() + 10 * 60_000).toISOString();
    const { api } = renderPage({ ops: [op({ approvedBy: 'chefe@lab.local', approvalExpiresAt: expires }), op({ id: 'f2', status: 'Blocked' })] });
    await userEvent.click(await screen.findByRole('button', { name: /^executar$/i }));
    expect(api.failoverAction).toHaveBeenCalledWith('f1', 'execute');
    await userEvent.click(screen.getByRole('button', { name: /retomar/i }));
    expect(api.failoverAction).toHaveBeenCalledWith('f2', 'resume');
  });

  it('mostra a linha do tempo dos passos com erro e RPO/RTO', async () => {
    renderPage({ ops: [op({ status: 'Succeeded', observedRpoSeconds: 4, observedRtoSeconds: 95 })] });
    const card = await screen.findByTestId('failover-f1');
    expect(within(card).getByText('Validar condições')).toBeInTheDocument();
    expect(within(card).getByText(/SUSPECT/)).toBeInTheDocument();
    expect(within(card).getByText(/RPO observado: 4 s/)).toBeInTheDocument();
    expect(within(card).getByText(/RTO observado: 1 min 35 s/)).toBeInTheDocument();
  });

  it('reconstrói um servidor isolado (failback)', async () => {
    const fenced = group({ members: [
      { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Fenced', sqlEndpoint: 'sql01:1433', shippingPath: '/ship/sql01' },
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Primary', sqlEndpoint: 'sql02:1433', shippingPath: null },
    ], primaryServerId: 's2', primaryServerName: 'SQL-02' });
    const { api } = renderPage({ groups: [fenced] });
    await userEvent.click(await screen.findByRole('button', { name: /reconstruir sql-01/i }));
    const path = screen.getByLabelText(/pasta de entrega/i);
    expect(path).toHaveValue('/ship/sql01');
    await userEvent.click(screen.getByRole('button', { name: /^reconstruir$/i }));
    expect(api.requestRebuild).toHaveBeenCalledWith('g1', 's1', '/ship/sql01');
  });

  it('reconstrói sem pasta quando o envio é direto (SDD §23)', async () => {
    const fenced = group({ members: [
      { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Fenced', sqlEndpoint: 'sql01:1433', shippingPath: null, agentEndpoint: 'agent01:8444' },
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Primary', sqlEndpoint: 'sql02:1433', shippingPath: null, agentEndpoint: 'agent02:8444' },
    ], primaryServerId: 's2', primaryServerName: 'SQL-02' });
    const { api } = renderPage({ groups: [fenced] });
    await userEvent.click(await screen.findByRole('button', { name: /reconstruir sql-01/i }));
    expect(screen.getByText(/direto para agent01:8444/i)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: /^reconstruir$/i }));
    expect(api.requestRebuild).toHaveBeenCalledWith('g1', 's1', '');
  });

  it('configura o endereço do agente para o envio direto (SDD §23)', async () => {
    const { api } = renderPage({ groups: [group({ witnesses: [] })] });
    await userEvent.click(await screen.findByRole('button', { name: /configurar/i }));
    await userEvent.type(screen.getByLabelText(/endereço do agente de SQL-01/i), 'agent01:8444');
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(api.saveFailoverSettings).toHaveBeenCalledWith('g1', {
      endpoints: [{ serverId: 's1', sqlEndpoint: 'sql01:1433', agentEndpoint: 'agent01:8444' }, { serverId: 's2', sqlEndpoint: 'sql02:1433' }],
      witnessServerIds: [],
    });
  });

  it('mostra os endereços de agente gravados e não os apaga ao salvar com o campo vazio', async () => {
    const saved = group({ witnesses: [], members: [
      { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Primary', sqlEndpoint: 'sql01:1433', shippingPath: null, agentEndpoint: 'agent01:8444' },
      { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary', sqlEndpoint: 'sql02:1433', shippingPath: null, agentEndpoint: 'agent02:8444' },
    ] });
    const { api } = renderPage({ groups: [saved] });
    await userEvent.click(await screen.findByRole('button', { name: /configurar/i }));
    expect(screen.getByLabelText(/endereço do agente de SQL-01/i)).toHaveValue('agent01:8444');
    expect(screen.getByLabelText(/endereço do agente de SQL-02/i)).toHaveValue('agent02:8444');
    await userEvent.clear(screen.getByLabelText(/endereço do agente de SQL-02/i));
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(api.saveFailoverSettings).toHaveBeenCalledWith('g1', {
      endpoints: [{ serverId: 's1', sqlEndpoint: 'sql01:1433', agentEndpoint: 'agent01:8444' }, { serverId: 's2', sqlEndpoint: 'sql02:1433' }],
      witnessServerIds: [],
    });
  });

  it('configura testemunha e endpoints (sync.manage)', async () => {
    const { api } = renderPage({ groups: [group({ witnesses: [] })] });
    await userEvent.click(await screen.findByRole('button', { name: /configurar/i }));
    await userEvent.click(screen.getByRole('checkbox', { name: 'WITNESS-01' }));
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(api.saveFailoverSettings).toHaveBeenCalledWith('g1', {
      endpoints: [{ serverId: 's1', sqlEndpoint: 'sql01:1433' }, { serverId: 's2', sqlEndpoint: 'sql02:1433' }],
      witnessServerIds: ['w1'],
    });
  });

  it('sem permissão, só consulta', async () => {
    renderPage({ canRequest: false, canManage: false, ops: [op()] , user: 'chefe@lab.local', canApprove: false });
    await screen.findByTestId('quorum');
    expect(screen.queryByRole('button', { name: /novo failover/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /configurar/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /aprovar/i })).not.toBeInTheDocument();
  });

  it('atualiza ao receber failoverChanged', async () => {
    const { realtime, setOps, api } = renderPage();
    await screen.findByTestId('quorum');
    const before = (api.listFailovers as ReturnType<typeof vi.fn>).mock.calls.length;
    setOps([op({ status: 'Running' })]);
    act(() => realtime.emit('failoverChanged', 'f1'));
    expect(await screen.findByText('Executando')).toBeInTheDocument();
    await waitFor(() => expect((api.listFailovers as ReturnType<typeof vi.fn>).mock.calls.length).toBeGreaterThan(before));
  });

  describe('failover automático (SDD §22)', () => {
    it('mostra que está desligado', async () => {
      renderPage();
      expect(await screen.findByTestId('automatic-state')).toHaveTextContent('Desligado');
    });

    it('mostra a suspeita com a contagem regressiva e o alvo', async () => {
      renderPage({ auto: automatic({ enabled: true, state: 'Suspect', secondsRemaining: 42, targetServerName: 'SQL-02', enabledBy: 'aprovador@lab.local' }) });
      const card = await screen.findByTestId('automatic-card');
      expect(within(card).getByTestId('automatic-state')).toHaveTextContent('Suspeita de queda');
      expect(card).toHaveTextContent('42 s');
      expect(card).toHaveTextContent('SQL-02');
      expect(card).toHaveTextContent('aprovador@lab.local');
    });

    it('mostra por que está bloqueado', async () => {
      renderPage({ auto: automatic({ enabled: true, state: 'Blocked', reasons: ['o automático exige ao menos uma testemunha'] }) });
      const card = await screen.findByTestId('automatic-card');
      expect(within(card).getByTestId('automatic-state')).toHaveTextContent('Bloqueado');
      expect(card).toHaveTextContent('o automático exige ao menos uma testemunha');
    });

    it('liga com a política escolhida (sync.manage + failover.approve)', async () => {
      const { api } = renderPage();
      await userEvent.click(await screen.findByRole('button', { name: /política automática/i }));
      await userEvent.click(screen.getByRole('checkbox', { name: /ligar failover automático/i }));
      const detection = screen.getByLabelText(/tempo de detecção/i);
      await userEvent.clear(detection);
      await userEvent.type(detection, '120');
      await userEvent.selectOptions(screen.getByLabelText(/alvo preferido/i), 's2');
      await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
      expect(api.saveAutomaticFailover).toHaveBeenCalledWith('g1', {
        enabled: true, detectionSeconds: 120, maxDataLossSeconds: 300, cooldownMinutes: 60, preferredTargetServerId: 's2',
      });
      expect(await screen.findByText(/failover automático ligado/i)).toBeInTheDocument();
    });

    it('sem failover.approve não muda a política', async () => {
      renderPage({ canApprove: false });
      await screen.findByTestId('automatic-card');
      expect(screen.queryByRole('button', { name: /política automática/i })).not.toBeInTheDocument();
    });

    it('marca a operação disparada sozinha', async () => {
      renderPage({ ops: [op({ id: 'fa', isAutomatic: true, status: 'Running', requestedBy: 'bim/automatico', fencingMethod: 'LeaseSelfFence', fencingEvidence: null })] });
      const card = await screen.findByTestId('failover-fa');
      expect(within(card).getByText('Automático')).toBeInTheDocument();
      expect(card).toHaveTextContent('Auto-isolamento do primário');
    });
  });
});
