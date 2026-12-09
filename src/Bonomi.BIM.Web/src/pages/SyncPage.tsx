import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Checkbox from '@mui/material/Checkbox';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import FormControlLabel from '@mui/material/FormControlLabel';
import FormGroup from '@mui/material/FormGroup';
import FormLabel from '@mui/material/FormLabel';
import IconButton from '@mui/material/IconButton';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import AddIcon from '@mui/icons-material/Add';
import ArrowForwardIcon from '@mui/icons-material/ArrowForward';
import HistoryIcon from '@mui/icons-material/HistoryOutlined';
import PauseIcon from '@mui/icons-material/PauseCircleOutlined';
import PlayIcon from '@mui/icons-material/PlayCircleOutlined';
import type { CreateSyncGroup, Database, ServerSummary, SyncGroup, SyncOperation } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatDateTime } from '../lib/databases';
import { blockReasonLabel, formatLag, operationLabel, syncStateLabel, syncStateTone } from '../lib/sync';

interface Props {
  loadGroups: () => Promise<SyncGroup[]>;
  loadOperations: (groupId: string) => Promise<SyncOperation[]>;
  pause: (groupId: string) => Promise<SyncGroup>;
  resume: (groupId: string) => Promise<SyncGroup>;
  canManage: boolean;
  loadServers: () => Promise<ServerSummary[]>;
  loadDatabases: (serverId: string) => Promise<Database[]>;
  createGroup: (body: CreateSyncGroup) => Promise<SyncGroup>;
  realtime?: RealtimeSource;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

function Kpi({ label, value, testId }: { label: string; value: string; testId: string }) {
  return (
    <Box sx={{ minWidth: 120 }}>
      <Typography variant="caption" color="text.secondary">{label}</Typography>
      <Typography variant="h5" sx={{ fontWeight: 700 }} data-testid={testId}>{value}</Typography>
    </Box>
  );
}

export function SyncPage({ loadGroups, loadOperations, pause, resume, canManage, loadServers, loadDatabases, createGroup, realtime }: Props) {
  const [groups, setGroups] = useState<SyncGroup[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [history, setHistory] = useState<{ group: SyncGroup; items: SyncOperation[] | null } | null>(null);
  const [creating, setCreating] = useState(false);
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      setGroups(await loadGroups());
      setError(null);
    } catch (e) {
      setError(errorText(e));
    }
  }, [loadGroups]);

  useEffect(() => { void refresh(); }, [refresh]);

  useEffect(() => {
    if (!realtime) return;
    return realtime.subscribe('syncChanged', (id) => {
      void refresh();
      setHistory((h) => {
        if (h && h.group.id === id) void loadOperations(h.group.id).then((items) => setHistory((cur) => (cur ? { ...cur, items } : cur)));
        return h;
      });
    });
  }, [realtime, refresh, loadOperations]);

  // Atraso "ao vivo" entre relatórios: reavalia a cada 10 s.
  useEffect(() => {
    const t = setInterval(() => void refresh(), 10_000);
    return () => clearInterval(t);
  }, [refresh]);

  const togglePause = async (g: SyncGroup) => {
    try {
      await (g.isPaused ? resume(g.id) : pause(g.id));
      setNotice({ text: `${g.name}: sincronização ${g.isPaused ? 'retomada' : 'pausada'}.`, severity: 'success' });
      await refresh();
    } catch (e) {
      setNotice({ text: `${g.name}: ${errorText(e)}`, severity: 'error' });
    }
  };

  const openHistory = async (g: SyncGroup) => {
    setHistory({ group: g, items: null });
    try {
      const items = await loadOperations(g.id);
      setHistory((h) => (h && h.group.id === g.id ? { ...h, items } : h));
    } catch (e) {
      setNotice({ text: `Histórico de ${g.name}: ${errorText(e)}`, severity: 'error' });
    }
  };

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'flex-start', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="h5" sx={{ fontWeight: 700 }}>Sincronização</Typography>
          <Typography variant="body1" color="text.secondary">
            Réplicas por backup e restauração de logs, entre os agentes (assíncrono, sem SQL Agent)
          </Typography>
        </Box>
        {canManage && <Button variant="contained" startIcon={<AddIcon />} onClick={() => setCreating(true)}>Novo grupo</Button>}
      </Stack>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar a sincronização ({error}).</Alert>}
      {groups?.length === 0 && (
        <Paper sx={{ p: 3 }}>
          <Typography variant="body2" color="text.secondary">
            Nenhum grupo de sincronização. Cadastre um primário, os bancos e os secundários para começar.
          </Typography>
        </Paper>
      )}

      <Stack spacing={2}>
        {groups?.map((g) => {
          const pending = g.replicas.reduce((n, r) => n + r.pendingFiles, 0);
          const secondaries = [...new Set(g.replicas.map((r) => r.serverName))];
          return (
            <Paper key={g.id} sx={{ p: 2.5 }} data-testid="sync-group">
              <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', mb: 2, gap: 2, flexWrap: 'wrap' }}>
                <Box>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <Typography variant="h6" sx={{ fontWeight: 700 }}>{g.name}</Typography>
                    <Chip size="small" variant="outlined" color={syncStateTone(g.state)} label={syncStateLabel(g.state)} />
                  </Stack>
                  <Typography variant="body2" color="text.secondary">{g.databases.join(', ')}</Typography>
                </Box>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <Box sx={{ textAlign: 'right' }}>
                    <Typography variant="caption" color="text.secondary">Primário</Typography>
                    <Typography variant="body1" sx={{ fontWeight: 700 }}>{g.primaryServerName}</Typography>
                  </Box>
                  <ArrowForwardIcon color="action" />
                  <Box>
                    <Typography variant="caption" color="text.secondary">{secondaries.length > 1 ? 'Secundários' : 'Secundário'}</Typography>
                    <Typography variant="body1" sx={{ fontWeight: 700 }}>{secondaries.join(', ')}</Typography>
                  </Box>
                </Stack>
                <Stack direction="row" spacing={0.5}>
                  <Tooltip title="Histórico">
                    <IconButton aria-label={`Histórico de ${g.name}`} onClick={() => void openHistory(g)}><HistoryIcon /></IconButton>
                  </Tooltip>
                  {canManage && (
                    <Tooltip title={g.isPaused ? 'Retomar' : 'Pausar'}>
                      <IconButton aria-label={`${g.isPaused ? 'Retomar' : 'Pausar'} ${g.name}`} onClick={() => void togglePause(g)}>
                        {g.isPaused ? <PlayIcon /> : <PauseIcon />}
                      </IconButton>
                    </Tooltip>
                  )}
                </Stack>
              </Stack>

              <Stack direction="row" spacing={4} sx={{ mb: 2, flexWrap: 'wrap' }}>
                <Kpi label="Atraso" value={formatLag(g.maxLagSeconds)} testId="kpi-lag" />
                <Kpi label="Pendências" value={String(pending)} testId="kpi-pending" />
                <Kpi label="Frequência" value={`${g.synchronizationIntervalSeconds} s`} testId="kpi-interval" />
                <Kpi label="Ponto de recuperação" value={formatDateTime(g.lastSuccessfulRestoreAt)} testId="kpi-rpo" />
              </Stack>

              <TableContainer>
                <Table size="small" aria-label={`réplicas de ${g.name}`}>
                  <TableHead>
                    <TableRow>
                      <TableCell>Banco</TableCell>
                      <TableCell>Secundário</TableCell>
                      <TableCell>Estado</TableCell>
                      <TableCell>SQL</TableCell>
                      <TableCell align="right">Atraso</TableCell>
                      <TableCell align="right">Pendências</TableCell>
                      <TableCell>LSN restaurado</TableCell>
                      <TableCell>Último relatório</TableCell>
                    </TableRow>
                  </TableHead>
                  <TableBody>
                    {g.replicas.map((r) => (
                      <TableRow key={`${r.memberId}-${r.databaseName}`}>
                        <TableCell sx={{ fontWeight: 600 }}>{r.databaseName}</TableCell>
                        <TableCell>
                          <Typography variant="body2">{r.serverName}</Typography>
                          <Typography variant="caption" color="text.secondary" sx={{ fontFamily: 'monospace' }}>{r.shippingPath}</Typography>
                        </TableCell>
                        <TableCell>
                          <Chip size="small" variant="outlined" color={syncStateTone(r.state)} label={syncStateLabel(r.state)} />
                          {(r.blockReason || r.lastError) && (
                            <Typography variant="caption" color="error" sx={{ display: 'block', maxWidth: 320 }}>
                              {blockReasonLabel(r.blockReason) || r.lastError}
                            </Typography>
                          )}
                        </TableCell>
                        <TableCell>{r.sqlState || '—'}</TableCell>
                        <TableCell align="right">{formatLag(r.lagSeconds)}</TableCell>
                        <TableCell align="right">{r.pendingFiles}</TableCell>
                        <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{r.restoredLsn ?? '—'}</TableCell>
                        <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(r.reportedAt)}</TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              </TableContainer>
            </Paper>
          );
        })}
      </Stack>

      <Dialog open={history !== null} onClose={() => setHistory(null)} maxWidth="lg" fullWidth>
        <DialogTitle>{history ? `Histórico de ${history.group.name}` : ''}</DialogTitle>
        <DialogContent>
          {history?.items?.length === 0 && <Typography variant="body2" color="text.secondary">Nenhuma operação registrada.</Typography>}
          {history?.items && history.items.length > 0 && (
            <Table size="small" aria-label="operações">
              <TableHead>
                <TableRow>
                  <TableCell>Quando</TableCell>
                  <TableCell>Operação</TableCell>
                  <TableCell>Secundário</TableCell>
                  <TableCell>Banco</TableCell>
                  <TableCell>Arquivo</TableCell>
                  <TableCell>LSN</TableCell>
                  <TableCell>Resultado</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {history.items.map((o) => (
                  <TableRow key={o.id}>
                    <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(o.occurredAt)}</TableCell>
                    <TableCell>{operationLabel(o.type)}</TableCell>
                    <TableCell>{o.serverName}</TableCell>
                    <TableCell>{o.databaseName}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{o.fileName}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{o.firstLsn && o.lastLsn ? `${o.firstLsn} → ${o.lastLsn}` : '—'}</TableCell>
                    <TableCell>
                      <Chip size="small" variant="outlined" color={o.succeeded ? 'success' : 'error'} label={o.succeeded ? 'Sucesso' : 'Falha'} />
                      {o.message && <Typography variant="caption" color="error" sx={{ display: 'block' }}>{o.message}</Typography>}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </DialogContent>
        <DialogActions><Button onClick={() => setHistory(null)}>Fechar</Button></DialogActions>
      </Dialog>

      {creating && (
        <CreateGroupDialog loadServers={loadServers} loadDatabases={loadDatabases} onClose={() => setCreating(false)}
          onCreate={async (body) => {
            const created = await createGroup(body);
            setCreating(false);
            setNotice({ text: `${created.name} criado. O primário fará o backup completo inicial e enviará aos secundários.`, severity: 'success' });
            await refresh();
          }} />
      )}

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)} anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} variant="filled">{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}

function CreateGroupDialog({ loadServers, loadDatabases, onClose, onCreate }: {
  loadServers: () => Promise<ServerSummary[]>;
  loadDatabases: (serverId: string) => Promise<Database[]>;
  onClose: () => void;
  onCreate: (body: CreateSyncGroup) => Promise<void>;
}) {
  const [servers, setServers] = useState<ServerSummary[]>([]);
  const [name, setName] = useState('');
  const [primary, setPrimary] = useState('');
  const [available, setAvailable] = useState<Database[]>([]);
  const [selected, setSelected] = useState<string[]>([]);
  const [secondary, setSecondary] = useState('');
  const [path, setPath] = useState('');
  const [interval, setInterval_] = useState('30');
  const [warning, setWarning] = useState('120');
  const [critical, setCritical] = useState('600');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => { void loadServers().then(setServers).catch((e) => setError(errorText(e))); }, [loadServers]);
  useEffect(() => {
    setSelected([]);
    if (!primary) { setAvailable([]); return; }
    void loadDatabases(primary)
      .then((dbs) => setAvailable(dbs.filter((d) => d.recoveryModel === 'Full' && d.state === 'ONLINE')))
      .catch((e) => setError(errorText(e)));
  }, [primary, loadDatabases]);

  const valid = name.trim() && primary && secondary && secondary !== primary && selected.length > 0 && path.trim();
  const submit = async () => {
    setBusy(true);
    setError(null);
    try {
      await onCreate({
        name: name.trim(), primaryServerId: primary, databases: selected,
        secondaries: [{ serverId: secondary, shippingPath: path.trim() }],
        synchronizationIntervalSeconds: Number(interval), warningLagSeconds: Number(warning), criticalLagSeconds: Number(critical),
      });
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };

  const native = { select: { native: true } } as const;
  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Novo grupo de sincronização</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {error && <Alert severity="error">{error}</Alert>}
          <TextField label="Nome do grupo" value={name} onChange={(e) => setName(e.target.value)} required />
          <TextField select label="Servidor primário" value={primary} onChange={(e) => setPrimary(e.target.value)} slotProps={{ ...native, inputLabel: { shrink: true } }} required>
            <option value="">Selecione</option>
            {servers.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
          </TextField>
          {primary && (
            <Box>
              <FormLabel>Bancos (somente FULL e ONLINE)</FormLabel>
              {available.length === 0 && <Typography variant="body2" color="text.secondary">Nenhum banco elegível reportado por este servidor.</Typography>}
              <FormGroup>
                {available.map((d) => (
                  <FormControlLabel key={d.id} label={d.name} control={
                    <Checkbox checked={selected.includes(d.name)}
                      onChange={(e) => setSelected((cur) => (e.target.checked ? [...cur, d.name] : cur.filter((x) => x !== d.name)))} />
                  } />
                ))}
              </FormGroup>
            </Box>
          )}
          <TextField select label="Servidor secundário" value={secondary} onChange={(e) => setSecondary(e.target.value)} slotProps={{ ...native, inputLabel: { shrink: true } }} required>
            <option value="">Selecione</option>
            {servers.filter((s) => s.id !== primary).map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
          </TextField>
          <TextField label="Pasta de entrega (vista pelo primário)" value={path} onChange={(e) => setPath(e.target.value)} required
            helperText="Compartilhamento da pasta de entrada do secundário, ex.: \\SQL-02\bim-inbox" />
          <Stack direction="row" spacing={2}>
            <TextField label="Frequência (s)" type="number" value={interval} onChange={(e) => setInterval_(e.target.value)} />
            <TextField label="Alerta (s)" type="number" value={warning} onChange={(e) => setWarning(e.target.value)} />
            <TextField label="Crítico (s)" type="number" value={critical} onChange={(e) => setCritical(e.target.value)} />
          </Stack>
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={!valid || busy} onClick={() => void submit()}>Criar</Button>
      </DialogActions>
    </Dialog>
  );
}
