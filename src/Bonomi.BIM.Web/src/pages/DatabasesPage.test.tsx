import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { DatabasesPage } from './DatabasesPage';
import { buildTheme } from '../theme';
import type { Backup, Database, OperationAccepted } from '../api/types';
import { createFakeRealtime } from '../api/realtime';
import { act } from 'react';
import type { RestoreTest } from '../api/types';

const chain = (state: string, extra: Partial<Database['backupChain']> = {}) => ({
  state, recoveryPoint: '2026-12-09T20:59:30Z', brokenAfterLsn: null, logsSinceFull: 12, lastFullAt: '2026-12-09T02:00:05Z',
  lastLogAt: '2026-12-09T20:59:30Z', ...extra,
});

const dbs: Database[] = [
  { id: 'd1', serverId: 's1', serverName: 'SQL-01', instanceName: 'MSSQLSERVER', name: 'FiadoDigital', version: '16.0.4135.4',
    edition: 'Express Edition (64-bit)', isExpress: true, state: 'ONLINE', recoveryModel: 'Full', dataSizeBytes: 8.6 * 1024 ** 3,
    logSizeBytes: 512 * 1024 ** 2, logUsedBytes: 20 * 1024 ** 2, activeConnections: 14, expressLimitStatus: 'Warning',
    expressUsagePercent: 86, backupChain: chain('Healthy'), reportedAt: '2026-12-09T21:00:00Z' },
  { id: 'd2', serverId: 's1', serverName: 'SQL-01', instanceName: 'MSSQLSERVER', name: 'Relatorios', version: '16.0.4135.4',
    edition: 'Express Edition (64-bit)', isExpress: true, state: 'ONLINE', recoveryModel: 'Simple', dataSizeBytes: 1024 ** 3,
    logSizeBytes: 64 * 1024 ** 2, logUsedBytes: null, activeConnections: 0, expressLimitStatus: 'Ok', expressUsagePercent: 10,
    backupChain: chain('Broken', { brokenAfterLsn: '46000000123456702001' }), reportedAt: '2026-12-09T21:00:00Z' },
  { id: 'd3', serverId: 's2', serverName: 'SQL-02', instanceName: 'MSSQLSERVER', name: 'Replica', version: '16.0.4135.4',
    edition: 'Developer Edition', isExpress: false, state: 'RESTORING', recoveryModel: 'Full', dataSizeBytes: 1024 ** 3,
    logSizeBytes: 64 * 1024 ** 2, logUsedBytes: 0, activeConnections: 0, expressLimitStatus: 'Ok', expressUsagePercent: 0,
    backupChain: chain('NoFullBackup'), reportedAt: '2026-12-09T21:00:00Z' },
];

const backups: Backup[] = [
  { id: 'b1', databaseId: 'd1', serverId: 's1', databaseName: 'FiadoDigital', backupType: 'TransactionLog', status: 'Verified',
    fileName: 'FiadoDigital_LOG_1.trn', sizeBytes: 81920, sha256: 'e'.repeat(64), firstLsn: '100', lastLsn: '200',
    startedAt: '2026-12-09T20:59:29Z', finishedAt: '2026-12-09T20:59:30Z', durationSeconds: 1, error: null, operationId: null },
  { id: 'b2', databaseId: 'd1', serverId: 's1', databaseName: 'FiadoDigital', backupType: 'Full', status: 'Failed',
    fileName: null, sizeBytes: 0, sha256: null, firstLsn: '0', lastLsn: '0', startedAt: '2026-12-09T02:00:00Z',
    finishedAt: '2026-12-09T02:00:00Z', durationSeconds: 0, error: 'disco cheio', operationId: null },
];

const accepted: OperationAccepted = { operationId: 'op', status: 'Pending', operationType: 'BackupFull', message: 'ok' };
type Request = (id: string, type: 'Full' | 'Log', key: string) => Promise<OperationAccepted>;

function renderPage(canRun = true, list: Database[] = dbs) {
  const realtime = createFakeRealtime();
  const load = vi.fn(() => Promise.resolve(list));
  const loadBackups = vi.fn((_: string) => Promise.resolve(backups));
  const request = vi.fn<Request>(() => Promise.resolve(accepted));
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <DatabasesPage loadDatabases={load} loadBackups={loadBackups} requestBackup={request} canRunBackups={canRun} realtime={realtime} />
    </ThemeProvider>,
  );
  return { realtime, load, loadBackups, request };
}

const unmanaged: Database = { ...dbs[1], id: 'd9', name: 'Transparencia', backupChain: chain('NoFullBackup', { lastFullAt: null }) };

describe('DatabasesPage', () => {
  it('esconde os bancos que o BIM não protege, com opção para mostrar (SDD §30, D55)', async () => {
    renderPage(true, [...dbs, unmanaged]);
    await screen.findByText('FiadoDigital');
    expect(screen.queryByText('Transparencia')).not.toBeInTheDocument();
    expect(screen.getByText(/1 outro banco do servidor oculto/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole('checkbox', { name: /Mostrar outros bancos do servidor/ }));
    expect(await screen.findByText('Transparencia')).toBeInTheDocument();
  });

  it('sem banco protegido, explica como escolher', async () => {
    renderPage(true, [unmanaged]);
    expect(await screen.findByText(/Nenhum banco protegido pelo BIM/)).toBeInTheDocument();
  });

  it('lista bancos com edição, tamanho, uso do Express, conexões e cadeia (RF050–RF055, RF062, RF076)', async () => {
    renderPage();
    const row = (await screen.findByText('FiadoDigital')).closest('tr')!;
    expect(within(row).getByText('SQL-01')).toBeInTheDocument();
    expect(within(row).getByText(/Express/)).toBeInTheDocument();
    expect(within(row).getByText('8,6 GB')).toBeInTheDocument();
    expect(within(row).getByText('86% do limite')).toBeInTheDocument();
    expect(within(row).getByText('14')).toBeInTheDocument();
    expect(within(row).getByText('Íntegra')).toBeInTheDocument();
    const broken = screen.getByText('Relatorios').closest('tr')!;
    expect(within(broken).getByText('Quebrada')).toBeInTheDocument();
  });

  it('réplica em RESTORING não acusa falta de backup: quem faz backup é o primário', async () => {
    renderPage();
    const row = (await screen.findByText('Replica')).closest('tr')!;
    expect(within(row).getByText('Réplica')).toBeInTheDocument();
    expect(within(row).getByText('Backups feitos no primário')).toBeInTheDocument();
    expect(within(row).queryByText('Sem backup completo')).not.toBeInTheDocument();
  });

  it('mostra o log em uso só quando o agente informa', async () => {
    renderPage();
    const full = (await screen.findByText('FiadoDigital')).closest('tr')!;
    expect(within(full).getByText(/20 MB em uso/)).toBeInTheDocument();
    const simple = screen.getByText('Relatorios').closest('tr')!;
    expect(within(simple).queryByText(/em uso/)).not.toBeInTheDocument();
  });

  it('backup de log só fica disponível no modelo FULL', async () => {
    renderPage();
    const full = (await screen.findByText('FiadoDigital')).closest('tr')!;
    expect(within(full).getByRole('button', { name: /backup de log de FiadoDigital/i })).toBeEnabled();
    const simple = screen.getByText('Relatorios').closest('tr')!;
    expect(within(simple).getByRole('button', { name: /backup de log de Relatorios/i })).toBeDisabled();
  });

  it('pede confirmação e solicita o backup completo (RF068)', async () => {
    const { request } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /backup completo de FiadoDigital/i }));
    await userEvent.click(screen.getByRole('button', { name: /confirmar/i }));
    await waitFor(() => expect(request).toHaveBeenCalledTimes(1));
    expect(request.mock.calls[0].slice(0, 2)).toEqual(['d1', 'Full']);
    expect(await screen.findByText(/backup completo de FiadoDigital solicitado/i)).toBeInTheDocument();
  });

  it('esconde ações para quem não tem backups.run', async () => {
    renderPage(false);
    await screen.findByText('FiadoDigital');
    expect(screen.queryByRole('button', { name: /backup completo/i })).not.toBeInTheDocument();
  });

  it('mostra o histórico de backups com falhas (RF075)', async () => {
    const { loadBackups } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /histórico de FiadoDigital/i }));
    expect(loadBackups).toHaveBeenCalledWith('d1');
    expect(await screen.findByText('FiadoDigital_LOG_1.trn')).toBeInTheDocument();
    expect(screen.getByText('100 → 200')).toBeInTheDocument();
    expect(screen.getByText('disco cheio')).toBeInTheDocument();
  });

  it('recarrega com eventos e avisa backup com falha (RF010, RF078)', async () => {
    const { realtime, load } = renderPage();
    await screen.findByText('FiadoDigital');
    realtime.emit('databasesChanged', 's1');
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));
    realtime.emit('backupRecorded', { ...backups[1] });
    expect(await screen.findByText(/backup completo de FiadoDigital falhou/i)).toBeInTheDocument();
  });
  it('mostra e dispara testes de restauração em banco isolado (CT019)', async () => {
    const realtime = createFakeRealtime();
    let tests: RestoreTest[] = [
      { id: 'r1', status: 'Succeeded', requestedBy: 'dba@lab', requestedAt: '2026-12-09T20:00:00Z', finishedAt: '2026-12-09T20:00:05Z',
        fullFile: 'F.bak', logsApplied: 7, recoveryPoint: '2026-12-09T19:59:30Z', checkDb: 'OK', rows: 1234, durationMs: 4200, error: null },
    ];
    const loadRestoreTests = vi.fn((_: string) => Promise.resolve(tests));
    const requestRestoreTest = vi.fn((_: string, _k: string) => Promise.resolve({ ...accepted, operationType: 'RestoreTest' }));
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DatabasesPage loadDatabases={() => Promise.resolve(dbs)} loadBackups={() => Promise.resolve([])} requestBackup={vi.fn<Request>()}
          canRunBackups realtime={realtime} loadRestoreTests={loadRestoreTests} requestRestoreTest={requestRestoreTest} />
      </ThemeProvider>,
    );
    await userEvent.click(await screen.findByRole('button', { name: 'Testes de restauração de FiadoDigital' }));
    const table = await screen.findByRole('table', { name: 'testes de restauração' });
    expect(within(table).getByText('Aprovado')).toBeInTheDocument();
    expect(within(table).getByText('1234')).toBeInTheDocument();
    expect(within(table).getByText('4,2 s')).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Testar agora' }));
    expect(requestRestoreTest).toHaveBeenCalledWith('d1', expect.any(String));

    tests = [{ ...tests[0], id: 'r2', status: 'Failed', error: 'Nenhum backup completo disponível.', checkDb: null, rows: null, logsApplied: null }, ...tests];
    act(() => realtime.emit('operationChanged', { operationType: 'RestoreTest', status: 'Failed' }));
    expect(await screen.findByText('Nenhum backup completo disponível.')).toBeInTheDocument();
  });

  it('abre a política de backup e mostra diferencial e mensal no histórico', async () => {
    const policy = {
      databaseId: 'd1', databaseName: 'FiadoDigital', isDefault: true, fullAtUtc: '02:00', fullEnabled: true, logIntervalSeconds: 30,
      differentialIntervalHours: 6, monthlyDay: 1, monthlyAtUtc: '03:00', fullRetentionDays: 30, differentialRetentionDays: 7,
      logRetentionDays: 7, monthlyRetentionMonths: 12, retentionEnabled: false, restoreTestDay: 'Sunday', restoreTestAtUtc: '04:00',
      updatedAt: null, updatedBy: null,
    };
    const loadPolicy = vi.fn((_: string) => Promise.resolve(policy));
    const history: Backup[] = [{ ...backups[0], id: 'b9', backupType: 'Differential' }, { ...backups[0], id: 'b10', backupType: 'Monthly' }];
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DatabasesPage loadDatabases={() => Promise.resolve(dbs)} loadBackups={() => Promise.resolve(history)}
          requestBackup={() => Promise.resolve(accepted)} canRunBackups loadBackupPolicy={loadPolicy}
          saveBackupPolicy={(_, b) => Promise.resolve({ ...policy, ...b })} />
      </ThemeProvider>,
    );
    await userEvent.click(await screen.findByLabelText('Política de backup de FiadoDigital'));
    expect(await screen.findByText('Política de backup de FiadoDigital')).toBeInTheDocument();
    expect(loadPolicy).toHaveBeenCalledWith('d1');
    await userEvent.click(screen.getByRole('button', { name: 'Cancelar' }));

    await userEvent.click(screen.getByLabelText('Histórico de FiadoDigital'));
    const table = await screen.findByRole('table', { name: 'backups' });
    expect(within(table).getByText('Diferencial')).toBeInTheDocument();
    expect(within(table).getByText('Mensal')).toBeInTheDocument();
  });

  it('abre a restauração a ponto no tempo e atualiza com o tempo real', async () => {
    const realtime = createFakeRealtime();
    const pit = {
      getRecoveryWindow: vi.fn((_: string) => Promise.resolve({ earliest: '2026-12-01T02:00:05Z', latest: '2026-12-10T09:30:00Z' })),
      previewPointInTime: vi.fn(),
      requestPointInTime: vi.fn(),
      listPointInTimeRestores: vi.fn((_: string) => Promise.resolve([])),
    };
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DatabasesPage loadDatabases={() => Promise.resolve(dbs)} loadBackups={() => Promise.resolve([])} realtime={realtime}
          requestBackup={() => Promise.resolve(accepted)} canRunBackups pointInTime={pit} canRestore />
      </ThemeProvider>,
    );
    await userEvent.click(await screen.findByLabelText('Restaurar FiadoDigital a ponto no tempo'));
    expect(await screen.findByText('Restaurar FiadoDigital a um ponto no tempo')).toBeInTheDocument();
    expect(pit.getRecoveryWindow).toHaveBeenCalledWith('d1');
    await waitFor(() => expect(pit.listPointInTimeRestores).toHaveBeenCalledTimes(1));

    act(() => realtime.emit('operationChanged', { operationType: 'PointInTimeRestore', status: 'Succeeded', target: 'database/FiadoDigital' }));
    await waitFor(() => expect(pit.listPointInTimeRestores).toHaveBeenCalledTimes(2));
    expect(await screen.findByText(/restauração a ponto no tempo concluída/)).toBeInTheDocument();
  });
});

describe('DatabasesPage — diagnóstico e opções (SDD §25)', () => {
  const withOptions: Database[] = [
    { ...dbs[0], autoClose: true, autoShrink: false, pageVerify: 'CHECKSUM', optionWarnings: ['AUTO_CLOSE ligado'], blockedSessions: 2, longestBlockSeconds: 45 },
    { ...dbs[1], autoClose: false, autoShrink: false, pageVerify: 'CHECKSUM', optionWarnings: [], blockedSessions: 0, longestBlockSeconds: 0 },
  ];

  function renderTools(canDiagnose = true, canManage = true) {
    const sqlTools = {
      diagnose: vi.fn(() => Promise.resolve(accepted)),
      getOperation: vi.fn(() => new Promise<never>(() => {})),
      fixOptions: vi.fn(() => Promise.resolve(accepted)),
      createDatabase: vi.fn(() => Promise.resolve(accepted)),
    };
    render(
      <ThemeProvider theme={buildTheme('dark')}>
        <DatabasesPage loadDatabases={() => Promise.resolve(withOptions)} loadBackups={() => Promise.resolve([])} requestBackup={() => Promise.resolve(accepted)}
          canRunBackups sqlTools={sqlTools} canDiagnose={canDiagnose} canManageDatabases={canManage} />
      </ThemeProvider>,
    );
    return sqlTools;
  }

  it('mostra avisos de opções e bloqueios, e corrige as opções', async () => {
    const tools = renderTools();
    const row = (await screen.findByText('FiadoDigital')).closest('tr')!;
    expect(within(row).getByText('AUTO_CLOSE ligado')).toBeInTheDocument();
    expect(within(row).getByText('2 bloqueadas · 45 s')).toBeInTheDocument();
    const other = screen.getByText('Relatorios').closest('tr')!;
    expect(within(other).queryByRole('button', { name: /Corrigir opções/ })).not.toBeInTheDocument();

    await userEvent.click(within(row).getByRole('button', { name: 'Corrigir opções de FiadoDigital' }));
    await userEvent.click(screen.getByRole('button', { name: 'Corrigir' }));
    await waitFor(() => expect(tools.fixOptions).toHaveBeenCalledWith('d1'));
    expect(await screen.findByText(/AUTO_CLOSE OFF/)).toBeInTheDocument();
  });

  it('abre o diagnóstico do servidor e o novo banco', async () => {
    const tools = renderTools();
    await screen.findByText('FiadoDigital');
    await userEvent.click(screen.getByRole('button', { name: 'Diagnóstico de SQL-01' }));
    await waitFor(() => expect(tools.diagnose).toHaveBeenCalledWith('s1', 'queries', 'cpu'));
    expect(screen.getByRole('tab', { name: 'Bloqueios' })).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Fechar' }));

    await userEvent.click(screen.getByRole('button', { name: 'Novo banco' }));
    expect(screen.getByLabelText('Nome do banco')).toBeInTheDocument();
  });

  it('esconde as ações sem as permissões', async () => {
    renderTools(false, false);
    const row = (await screen.findByText('FiadoDigital')).closest('tr')!;
    expect(within(row).getByText('AUTO_CLOSE ligado')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Novo banco' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Diagnóstico de/ })).not.toBeInTheDocument();
    expect(within(row).queryByRole('button', { name: /Corrigir opções/ })).not.toBeInTheDocument();
  });
});
