import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogContentText from '@mui/material/DialogContentText';
import DialogTitle from '@mui/material/DialogTitle';
import IconButton from '@mui/material/IconButton';
import LinearProgress from '@mui/material/LinearProgress';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import BackupIcon from '@mui/icons-material/BackupOutlined';
import ReceiptIcon from '@mui/icons-material/ReceiptLongOutlined';
import HistoryIcon from '@mui/icons-material/HistoryOutlined';
import RestoreIcon from '@mui/icons-material/SettingsBackupRestoreOutlined';
import PolicyIcon from '@mui/icons-material/EventRepeatOutlined';
import { BackupPolicyDialog } from '../components/BackupPolicyDialog';
import { PointInTimeDialog, type PointInTimeApi } from '../components/PointInTimeDialog';
import PointInTimeIcon from '@mui/icons-material/HistoryToggleOffOutlined';
import FixIcon from '@mui/icons-material/BuildCircleOutlined';
import DiagnosticsIcon from '@mui/icons-material/QueryStatsOutlined';
import AddIcon from '@mui/icons-material/Add';
import Stack from '@mui/material/Stack';
import { SqlDiagnosticsDialog, type SqlDiagnosticsApi } from '../components/SqlDiagnosticsDialog';
import { NewDatabaseDialog } from '../components/NewDatabaseDialog';
import type { Backup, BackupPolicy, CreateDatabase, Database, Operation, OperationAccepted, RestoreTest, SaveBackupPolicy } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatBytes } from '../lib/docker';
import { blockingLabel, chainLabel, isManaged, isReplica, chainTone, formatDateTime, formatDuration, optionFixes } from '../lib/databases';
import Checkbox from '@mui/material/Checkbox';
import FormControlLabel from '@mui/material/FormControlLabel';

type BackupKind = 'Full' | 'Log';

interface Props {
  loadDatabases: () => Promise<Database[]>;
  loadBackups: (databaseId: string) => Promise<Backup[]>;
  requestBackup: (databaseId: string, type: BackupKind, idempotencyKey: string) => Promise<OperationAccepted>;
  canRunBackups: boolean;
  realtime?: RealtimeSource;
  /** CT019: teste de restauração em banco isolado. */
  loadRestoreTests?: (databaseId: string) => Promise<RestoreTest[]>;
  requestRestoreTest?: (databaseId: string, idempotencyKey: string) => Promise<OperationAccepted>;
  /** Política de backup por banco (SDD §19.2). */
  loadBackupPolicy?: (databaseId: string) => Promise<BackupPolicy>;
  saveBackupPolicy?: (databaseId: string, body: SaveBackupPolicy) => Promise<BackupPolicy>;
  /** Restauração a ponto no tempo (SDD §20). */
  pointInTime?: PointInTimeApi;
  canRestore?: boolean;
  /** Diagnóstico, correção de opções e banco novo (SDD §25). */
  sqlTools?: SqlToolsApi;
  canDiagnose?: boolean;
  canManageDatabases?: boolean;
}

export interface SqlToolsApi extends SqlDiagnosticsApi {
  fixOptions: (databaseId: string) => Promise<OperationAccepted>;
  createDatabase: (serverId: string, body: CreateDatabase) => Promise<OperationAccepted>;
}

const backupTypeLabel: Record<string, string> = { Full: 'Completo', TransactionLog: 'Log', Differential: 'Diferencial', Monthly: 'Mensal' };

const restoreStatus: Record<string, { label: string; color: 'success' | 'error' | 'info' | 'warning' }> = {
  Succeeded: { label: 'Aprovado', color: 'success' }, Failed: { label: 'Falhou', color: 'error' }, Expired: { label: 'Expirado', color: 'warning' },
  Pending: { label: 'Aguardando', color: 'info' }, Dispatched: { label: 'Executando', color: 'info' }, Running: { label: 'Executando', color: 'info' },
};

const kindLabel: Record<BackupKind, string> = { Full: 'Backup completo', Log: 'Backup de log' };
const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`);

export function DatabasesPage({ loadDatabases, loadBackups, requestBackup, canRunBackups, realtime, loadRestoreTests, requestRestoreTest,
  loadBackupPolicy, saveBackupPolicy, pointInTime, canRestore = false, sqlTools, canDiagnose = false, canManageDatabases = false }: Props) {
  const [diagnoseFor, setDiagnoseFor] = useState<{ id: string; name: string } | null>(null);
  const [fixFor, setFixFor] = useState<Database | null>(null);
  const [creating, setCreating] = useState(false);
  const [policyFor, setPolicyFor] = useState<Database | null>(null);
  const [pitFor, setPitFor] = useState<Database | null>(null);
  const [pitRefresh, setPitRefresh] = useState(0);
  const [restoreTests, setRestoreTests] = useState<{ db: Database; items: RestoreTest[] | null } | null>(null);
  const [databases, setDatabases] = useState<Database[] | null>(null);
  const [showAll, setShowAll] = useState(false);
  const visible = (databases ?? []).filter((d) => showAll || isManaged(d));
  const hiddenCount = (databases?.length ?? 0) - (databases ?? []).filter(isManaged).length;
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState<{ db: Database; kind: BackupKind } | null>(null);
  const [history, setHistory] = useState<{ db: Database; items: Backup[] | null } | null>(null);
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' | 'info' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      setDatabases(await loadDatabases());
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [loadDatabases]);

  const openHistory = useCallback(async (db: Database) => {
    setHistory({ db, items: null });
    try { setHistory({ db, items: await loadBackups(db.id) }); }
    catch (e) { setHistory(null); setNotice({ text: `Não foi possível carregar o histórico: ${e instanceof Error ? e.message : e}`, severity: 'error' }); }
  }, [loadBackups]);

  useEffect(() => { void refresh(); }, [refresh]);

  const openRestoreTests = useCallback(async (db: Database) => {
    if (!loadRestoreTests) return;
    setRestoreTests((cur) => (cur && cur.db.id === db.id ? cur : { db, items: null }));
    try {
      const items = await loadRestoreTests(db.id);
      setRestoreTests((cur) => (cur && cur.db.id === db.id ? { db, items } : cur));
    } catch (e) {
      setNotice({ text: `Não foi possível carregar os testes de restauração: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  }, [loadRestoreTests]);

  const runRestoreTest = async (db: Database) => {
    if (!requestRestoreTest) return;
    try {
      await requestRestoreTest(db.id, newKey());
      setNotice({ text: `Teste de restauração de ${db.name} solicitado. O banco de produção não é alterado.`, severity: 'info' });
      await openRestoreTests(db);
    } catch (e) {
      setNotice({ text: `Não foi possível solicitar o teste: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  useEffect(() => {
    if (!realtime) return;
    const offs = [
      realtime.subscribe('databasesChanged', () => void refresh()),
      realtime.subscribe('backupRecorded', (payload) => {
        const b = payload as Backup;
        if (b.status !== 'Verified')
          setNotice({ text: `Backup ${(backupTypeLabel[b.backupType] ?? b.backupType).toLowerCase()} de ${b.databaseName} falhou: ${b.error ?? b.status}`, severity: 'error' });
        setHistory((h) => (h && h.db.id === b.databaseId ? { ...h, items: [b, ...(h.items ?? []).filter((x) => x.id !== b.id)] } : h));
      }),
      realtime.subscribe('operationChanged', (payload) => {
        const op = payload as Operation;
        if (op.operationType === 'PointInTimeRestore') {
          setPitRefresh((n) => n + 1);
          if (op.status === 'Succeeded') setNotice({ text: `${op.target ?? 'Banco'}: restauração a ponto no tempo concluída.`, severity: 'success' });
          if (op.status === 'Failed' || op.status === 'Expired') setNotice({ text: `${op.target ?? 'Banco'}: restauração a ponto no tempo falhou.`, severity: 'error' });
          return;
        }
        if (op.operationType === 'RestoreTest') {
          setRestoreTests((cur) => { if (cur) void openRestoreTests(cur.db); return cur; });
          return;
        }
        if (op.operationType === 'CreateDatabase' || op.operationType === 'SetDatabaseOption') {
          const what = op.operationType === 'CreateDatabase' ? 'criação do banco' : 'correção de opções';
          if (op.status === 'Succeeded') { setNotice({ text: `${op.target ?? 'Banco'}: ${what} concluída.`, severity: 'success' }); void refresh(); }
          if (op.status === 'Failed' || op.status === 'Expired') setNotice({ text: `${op.target ?? 'Banco'}: ${what} falhou${op.error ? ` (${op.error})` : ''}.`, severity: 'error' });
          return;
        }
        if (!op.operationType.startsWith('Backup')) return;
        if (op.status === 'Succeeded') setNotice({ text: `${op.target ?? 'Backup'}: backup concluído e verificado.`, severity: 'success' });
        if (op.status === 'Expired') setNotice({ text: `${op.target ?? 'Backup'}: o agente não executou a tempo.`, severity: 'error' });
      }),
    ];
    return () => offs.forEach((off) => off());
  }, [realtime, refresh, openRestoreTests]);

  const servers = [...new Map((databases ?? []).map((d) => [d.serverId, { id: d.serverId, name: d.serverName }])).values()]
    .sort((a, b) => a.name.localeCompare(b.name));

  const confirmFix = async () => {
    if (!fixFor || !sqlTools) return;
    const db = fixFor;
    setFixFor(null);
    try {
      await sqlTools.fixOptions(db.id);
      setNotice({ text: `Correção de ${db.name} pedida (${optionFixes(db).join(', ')}). Aguardando o agente.`, severity: 'info' });
    } catch (e) {
      setNotice({ text: `Não foi possível corrigir ${db.name}: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  const confirm = async () => {
    if (!pending) return;
    const { db, kind } = pending;
    setPending(null);
    try {
      await requestBackup(db.id, kind, newKey());
      setNotice({ text: `${kindLabel[kind]} de ${db.name} solicitado. Aguardando o agente.`, severity: 'info' });
    } catch (e) {
      setNotice({ text: `Não foi possível solicitar o backup de ${db.name}: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'flex-start', justifyContent: 'space-between', flexWrap: 'wrap', gap: 1 }}>
        <Box>
          <Typography variant="h5" sx={{ fontWeight: 700 }}>Bancos</Typography>
          <Typography variant="body1" color="text.secondary" sx={{ mb: 2 }}>SQL Server monitorado pelos agentes, com a cadeia de backups</Typography>
        </Box>
        <Stack direction="row" spacing={1}>
          {sqlTools && canDiagnose && servers.map((s) => (
            <Button key={s.id} size="small" variant="outlined" startIcon={<DiagnosticsIcon />} aria-label={`Diagnóstico de ${s.name}`}
              onClick={() => setDiagnoseFor(s)}>{`Diagnóstico ${s.name}`}</Button>
          ))}
          {sqlTools && canManageDatabases && servers.length > 0 && (
            <Button size="small" variant="contained" startIcon={<AddIcon />} onClick={() => setCreating(true)}>Novo banco</Button>
          )}
        </Stack>
      </Stack>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os bancos ({error}).</Alert>}

      {databases && databases.length > 0 && (
        <Stack direction="row" spacing={2} sx={{ mb: 1, alignItems: 'center' }}>
          <FormControlLabel control={<Checkbox size="small" checked={showAll} onChange={(e) => setShowAll(e.target.checked)} />}
            label="Mostrar outros bancos do servidor" />
          {!showAll && hiddenCount > 0 && (
            <Typography variant="caption" color="text.secondary">
              {hiddenCount === 1 ? '1 outro banco do servidor oculto' : `${hiddenCount} outros bancos do servidor ocultos`} (só monitorados, sem backup do BIM)
            </Typography>
          )}
        </Stack>
      )}

      <TableContainer component={Paper}>
        <Table size="small" aria-label="bancos">
          <TableHead>
            <TableRow>
              <TableCell>Banco</TableCell>
              <TableCell>Servidor</TableCell>
              <TableCell>Edição</TableCell>
              <TableCell>Recuperação</TableCell>
              <TableCell align="right">Dados</TableCell>
              <TableCell align="right">Log</TableCell>
              <TableCell align="right">Conexões</TableCell>
              <TableCell>Cadeia de backups</TableCell>
              <TableCell align="right">Ações</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {databases?.length === 0 && (
              <TableRow><TableCell colSpan={9}><Typography variant="body2" color="text.secondary">Nenhum banco reportado pelos agentes.</Typography></TableCell></TableRow>
            )}
            {databases && databases.length > 0 && visible.length === 0 && (
              <TableRow><TableCell colSpan={9}><Typography variant="body2" color="text.secondary">
                Nenhum banco protegido pelo BIM. Marque "Mostrar outros bancos do servidor" e ligue "Backup automático pelo BIM" na política do banco.
              </Typography></TableCell></TableRow>
            )}
            {visible.map((d) => (
              <TableRow key={d.id} hover>
                <TableCell>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>{d.name}</Typography>
                  <Typography variant="caption" color="text.secondary">{d.instanceName} · {d.state}</Typography>
                  {(!!d.optionWarnings?.length || blockingLabel(d)) && (
                    <Stack direction="row" spacing={0.5} sx={{ mt: 0.5, flexWrap: 'wrap', gap: 0.5 }}>
                      {d.optionWarnings?.map((w) => <Chip key={w} size="small" color="warning" variant="outlined" label={w} />)}
                      {blockingLabel(d) && (
                        <Tooltip title="Sessões esperando por um bloqueio agora e a maior espera">
                          <Chip size="small" color={(d.longestBlockSeconds ?? 0) >= 120 ? 'error' : 'warning'} label={blockingLabel(d)} />
                        </Tooltip>
                      )}
                    </Stack>
                  )}
                </TableCell>
                <TableCell sx={{ whiteSpace: 'nowrap' }}>{d.serverName}</TableCell>
                <TableCell>
                  <Typography variant="body2">{d.edition.replace(/ \(64-bit\)$/, '')}</Typography>
                  <Typography variant="caption" color="text.secondary">{d.version}</Typography>
                </TableCell>
                <TableCell>{d.recoveryModel.toUpperCase()}</TableCell>
                <TableCell align="right" sx={{ minWidth: 120 }}>
                  <Typography variant="body2">{formatBytes(d.dataSizeBytes)}</Typography>
                  {d.isExpress && (
                    <>
                      <LinearProgress variant="determinate" value={Math.min(100, d.expressUsagePercent)} sx={{ height: 4, borderRadius: 2, my: 0.5 }}
                        color={d.expressLimitStatus === 'Critical' ? 'error' : d.expressLimitStatus === 'Warning' ? 'warning' : 'success'} />
                      <Typography variant="caption" color="text.secondary">{`${Math.round(d.expressUsagePercent)}% do limite`}</Typography>
                    </>
                  )}
                </TableCell>
                <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                  <Typography variant="body2">{formatBytes(d.logSizeBytes)}</Typography>
                  {d.logUsedBytes != null && (
                    <Typography variant="caption" color="text.secondary">{`${formatBytes(d.logUsedBytes)} em uso`}</Typography>
                  )}
                </TableCell>
                <TableCell align="right">{d.activeConnections}</TableCell>
                <TableCell>
                  {isReplica(d) ? (
                    <>
                      {/* Réplica em RESTORING não faz backup próprio: a cadeia que vale é a do primário. */}
                      <Chip size="small" variant="outlined" color="info" label="Réplica" />
                      <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>Backups feitos no primário</Typography>
                    </>
                  ) : (
                    <>
                      <Tooltip title={d.backupChain.brokenAfterLsn ? `Falta log depois do LSN ${d.backupChain.brokenAfterLsn}` : ''}>
                        <Chip size="small" variant="outlined" color={chainTone(d.backupChain.state)} label={chainLabel(d.backupChain.state)} />
                      </Tooltip>
                      <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                        {d.backupChain.recoveryPoint ? `Recuperável até ${formatDateTime(d.backupChain.recoveryPoint)}` : 'Sem ponto de recuperação'}
                      </Typography>
                    </>
                  )}
                </TableCell>
                <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                  {sqlTools && canManageDatabases && optionFixes(d).length > 0 && (
                    <Tooltip title="Corrigir opções">
                      <IconButton size="small" color="warning" aria-label={`Corrigir opções de ${d.name}`} onClick={() => setFixFor(d)}>
                        <FixIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>
                  )}
                  <Tooltip title="Histórico de backups">
                    <IconButton size="small" aria-label={`Histórico de ${d.name}`} onClick={() => void openHistory(d)}><HistoryIcon fontSize="small" /></IconButton>
                  </Tooltip>
                  {loadRestoreTests && (
                    <Tooltip title="Testes de restauração">
                      <IconButton size="small" aria-label={`Testes de restauração de ${d.name}`} onClick={() => void openRestoreTests(d)}>
                        <RestoreIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>
                  )}
                  {pointInTime && (
                    <Tooltip title="Restaurar a ponto no tempo">
                      <IconButton size="small" aria-label={`Restaurar ${d.name} a ponto no tempo`} onClick={() => setPitFor(d)}>
                        <PointInTimeIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>
                  )}
                  {loadBackupPolicy && saveBackupPolicy && (
                    <Tooltip title="Política de backup">
                      <IconButton size="small" aria-label={`Política de backup de ${d.name}`} onClick={() => setPolicyFor(d)}>
                        <PolicyIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>
                  )}
                  {canRunBackups && (
                    <>
                      <Tooltip title={kindLabel.Full}>
                        <span>
                          <IconButton size="small" aria-label={`Backup completo de ${d.name}`} disabled={d.state !== 'ONLINE'}
                            onClick={() => setPending({ db: d, kind: 'Full' })}><BackupIcon fontSize="small" /></IconButton>
                        </span>
                      </Tooltip>
                      <Tooltip title={d.recoveryModel === 'Full' ? kindLabel.Log : 'Backup de log exige modelo FULL'}>
                        <span>
                          <IconButton size="small" aria-label={`Backup de log de ${d.name}`} disabled={d.state !== 'ONLINE' || d.recoveryModel !== 'Full'}
                            onClick={() => setPending({ db: d, kind: 'Log' })}><ReceiptIcon fontSize="small" /></IconButton>
                        </span>
                      </Tooltip>
                    </>
                  )}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>

      <Dialog open={fixFor !== null} onClose={() => setFixFor(null)}>
        <DialogTitle>{fixFor ? `Corrigir opções de ${fixFor.name}?` : ''}</DialogTitle>
        <DialogContent>
          <DialogContentText>
            O agente desliga AUTO_CLOSE e AUTO_SHRINK e liga PAGE_VERIFY CHECKSUM, só no que estiver diferente. As conexões continuam.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setFixFor(null)}>Cancelar</Button>
          <Button variant="contained" onClick={() => void confirmFix()}>Corrigir</Button>
        </DialogActions>
      </Dialog>

      {diagnoseFor && sqlTools && (
        <SqlDiagnosticsDialog serverId={diagnoseFor.id} serverName={diagnoseFor.name} api={sqlTools} onClose={() => setDiagnoseFor(null)} />
      )}

      {creating && sqlTools && (
        <NewDatabaseDialog servers={servers} create={sqlTools.createDatabase} onClose={() => setCreating(false)}
          onCreated={(name, serverName) => {
            setCreating(false);
            setNotice({ text: `Banco ${name} pedido em ${serverName}. Ele aparece na lista quando o agente terminar.`, severity: 'info' });
          }} />
      )}

      <Dialog open={pending !== null} onClose={() => setPending(null)}>
        <DialogTitle>{pending ? `${kindLabel[pending.kind]} de ${pending.db.name}?` : ''}</DialogTitle>
        <DialogContent>
          <DialogContentText>
            {pending ? `O agente de ${pending.db.serverName} executa o backup com CHECKSUM, verifica o arquivo e registra o SHA-256.` : ''}
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPending(null)}>Cancelar</Button>
          <Button variant="contained" onClick={() => void confirm()}>Confirmar</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={history !== null} onClose={() => setHistory(null)} maxWidth="lg" fullWidth>
        <DialogTitle>{history ? `Backups de ${history.db.name}` : ''}</DialogTitle>
        <DialogContent>
          {history?.items === null && <LinearProgress />}
          {history?.items?.length === 0 && <Typography variant="body2" color="text.secondary">Nenhum backup registrado.</Typography>}
          {history?.items && history.items.length > 0 && (
            <Table size="small" aria-label="backups">
              <TableHead>
                <TableRow>
                  <TableCell>Concluído</TableCell>
                  <TableCell>Tipo</TableCell>
                  <TableCell>Situação</TableCell>
                  <TableCell>Arquivo</TableCell>
                  <TableCell align="right">Tamanho</TableCell>
                  <TableCell>LSN</TableCell>
                  <TableCell align="right">Duração</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {history.items.map((b) => (
                  <TableRow key={b.id}>
                    <TableCell>{formatDateTime(b.finishedAt)}</TableCell>
                    <TableCell>{backupTypeLabel[b.backupType] ?? b.backupType}</TableCell>
                    <TableCell>
                      <Chip size="small" variant="outlined" label={b.status === 'Verified' ? 'Verificado' : b.status === 'Failed' ? 'Falhou' : 'Falha na cópia'}
                        color={b.status === 'Verified' ? 'success' : 'error'} />
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>
                      {b.fileName ?? '—'}
                      {b.error && <Typography variant="caption" color="error" sx={{ display: 'block', fontFamily: 'inherit' }}>{b.error}</Typography>}
                    </TableCell>
                    <TableCell align="right">{b.sizeBytes ? formatBytes(b.sizeBytes) : '—'}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{b.status === 'Failed' ? '—' : `${b.firstLsn} → ${b.lastLsn}`}</TableCell>
                    <TableCell align="right">{formatDuration(b.durationSeconds)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </DialogContent>
        <DialogActions><Button onClick={() => setHistory(null)}>Fechar</Button></DialogActions>
      </Dialog>

      <Dialog open={restoreTests !== null} onClose={() => setRestoreTests(null)} maxWidth="lg" fullWidth>
        <DialogTitle>{restoreTests ? `Testes de restauração de ${restoreTests.db.name}` : ''}</DialogTitle>
        <DialogContent>
          <DialogContentText sx={{ mb: 2 }}>
            O agente restaura o último backup completo e os logs em um banco separado, roda DBCC CHECKDB e apaga o banco de teste.
            O banco de produção não é alterado.
          </DialogContentText>
          {restoreTests?.items === null && <LinearProgress />}
          {restoreTests?.items?.length === 0 && <Typography variant="body2" color="text.secondary">Nenhum teste ainda.</Typography>}
          {!!restoreTests?.items?.length && (
            <Table size="small" aria-label="testes de restauração">
              <TableHead>
                <TableRow>
                  <TableCell>Pedido</TableCell>
                  <TableCell>Situação</TableCell>
                  <TableCell>Ponto de recuperação</TableCell>
                  <TableCell align="right">Logs</TableCell>
                  <TableCell>CHECKDB</TableCell>
                  <TableCell align="right">Linhas</TableCell>
                  <TableCell align="right">Duração</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {restoreTests.items.map((t) => (
                  <TableRow key={t.id}>
                    <TableCell>
                      {formatDateTime(t.requestedAt)}
                      <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>{t.requestedBy ?? ''}</Typography>
                    </TableCell>
                    <TableCell>
                      <Chip size="small" variant="outlined" label={restoreStatus[t.status]?.label ?? t.status} color={restoreStatus[t.status]?.color ?? 'info'} />
                      {t.error && <Typography variant="caption" color="error" sx={{ display: 'block' }}>{t.error}</Typography>}
                    </TableCell>
                    <TableCell>{formatDateTime(t.recoveryPoint)}</TableCell>
                    <TableCell align="right">{t.logsApplied ?? '—'}</TableCell>
                    <TableCell>{t.checkDb ?? '—'}</TableCell>
                    <TableCell align="right">{t.rows ?? '—'}</TableCell>
                    <TableCell align="right">{t.durationMs === null ? '—' : formatDuration(t.durationMs / 1000)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </DialogContent>
        <DialogActions>
          {canRunBackups && requestRestoreTest && restoreTests && (
            <Button variant="contained" disabled={restoreTests.db.state !== 'ONLINE'} onClick={() => void runRestoreTest(restoreTests.db)}>
              Testar agora
            </Button>
          )}
          <Button onClick={() => setRestoreTests(null)}>Fechar</Button>
        </DialogActions>
      </Dialog>

      {policyFor && loadBackupPolicy && saveBackupPolicy && (
        <BackupPolicyDialog database={policyFor} load={loadBackupPolicy} save={saveBackupPolicy} canEdit={canRunBackups}
          onClose={() => setPolicyFor(null)}
          onSaved={() => setNotice({ text: `Política de ${policyFor.name} salva. O agente aplica em até 1 minuto.`, severity: 'success' })} />
      )}

      {pitFor && pointInTime && (
        <PointInTimeDialog database={pitFor} api={pointInTime} canRestore={canRestore} refreshKey={pitRefresh}
          onClose={() => setPitFor(null)} onNotice={(text, severity) => setNotice({ text, severity })} />
      )}

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} sx={{ width: '100%' }}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
