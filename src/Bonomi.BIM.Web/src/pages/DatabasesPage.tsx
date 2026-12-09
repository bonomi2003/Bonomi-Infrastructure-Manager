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
import type { Backup, Database, Operation, OperationAccepted } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatBytes } from '../lib/docker';
import { chainLabel, chainTone, formatDateTime, formatDuration } from '../lib/databases';

type BackupKind = 'Full' | 'Log';

interface Props {
  loadDatabases: () => Promise<Database[]>;
  loadBackups: (databaseId: string) => Promise<Backup[]>;
  requestBackup: (databaseId: string, type: BackupKind, idempotencyKey: string) => Promise<OperationAccepted>;
  canRunBackups: boolean;
  realtime?: RealtimeSource;
}

const kindLabel: Record<BackupKind, string> = { Full: 'Backup completo', Log: 'Backup de log' };
const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`);

export function DatabasesPage({ loadDatabases, loadBackups, requestBackup, canRunBackups, realtime }: Props) {
  const [databases, setDatabases] = useState<Database[] | null>(null);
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

  useEffect(() => {
    if (!realtime) return;
    const offs = [
      realtime.subscribe('databasesChanged', () => void refresh()),
      realtime.subscribe('backupRecorded', (payload) => {
        const b = payload as Backup;
        if (b.status !== 'Verified')
          setNotice({ text: `Backup ${b.backupType} de ${b.databaseName} falhou: ${b.error ?? b.status}`, severity: 'error' });
        setHistory((h) => (h && h.db.id === b.databaseId ? { ...h, items: [b, ...(h.items ?? []).filter((x) => x.id !== b.id)] } : h));
      }),
      realtime.subscribe('operationChanged', (payload) => {
        const op = payload as Operation;
        if (!op.operationType.startsWith('Backup')) return;
        if (op.status === 'Succeeded') setNotice({ text: `${op.target ?? 'Backup'}: backup concluído e verificado.`, severity: 'success' });
        if (op.status === 'Expired') setNotice({ text: `${op.target ?? 'Backup'}: o agente não executou a tempo.`, severity: 'error' });
      }),
    ];
    return () => offs.forEach((off) => off());
  }, [realtime, refresh]);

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
      <Typography variant="h5" sx={{ fontWeight: 700 }}>Bancos</Typography>
      <Typography variant="body1" color="text.secondary" sx={{ mb: 2 }}>SQL Server monitorado pelos agentes, com a cadeia de backups</Typography>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os bancos ({error}).</Alert>}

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
            {databases?.map((d) => (
              <TableRow key={d.id} hover>
                <TableCell>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>{d.name}</Typography>
                  <Typography variant="caption" color="text.secondary">{d.instanceName} · {d.state}</Typography>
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
                  <Tooltip title={d.backupChain.brokenAfterLsn ? `Falta log depois do LSN ${d.backupChain.brokenAfterLsn}` : ''}>
                    <Chip size="small" variant="outlined" color={chainTone(d.backupChain.state)} label={chainLabel(d.backupChain.state)} />
                  </Tooltip>
                  <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                    {d.backupChain.recoveryPoint ? `Recuperável até ${formatDateTime(d.backupChain.recoveryPoint)}` : 'Sem ponto de recuperação'}
                  </Typography>
                </TableCell>
                <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                  <Tooltip title="Histórico de backups">
                    <IconButton size="small" aria-label={`Histórico de ${d.name}`} onClick={() => void openHistory(d)}><HistoryIcon fontSize="small" /></IconButton>
                  </Tooltip>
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
                    <TableCell>{b.backupType === 'Full' ? 'Completo' : 'Log'}</TableCell>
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

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} sx={{ width: '100%' }}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
