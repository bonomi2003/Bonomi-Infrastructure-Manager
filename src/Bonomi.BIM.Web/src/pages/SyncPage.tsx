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
import EditIcon from '@mui/icons-material/EditOutlined';
import DeleteIcon from '@mui/icons-material/DeleteOutlined';
import { FolderPicker, type FolderApi } from '../components/FolderPicker';
import type { CreateSyncGroup, Database, ServerSummary, SyncGroup, SyncOperation, SyncSecondary } from '../api/types';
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
  changeShippingPath: (groupId: string, memberId: string, shippingPath: string, agentEndpoint: string | null) => Promise<SyncGroup>;
  removeGroup: (groupId: string, reason: string) => Promise<void>;
  addSecondary: (groupId: string, body: SyncSecondary) => Promise<SyncGroup>;
  folders: FolderApi;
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

export function SyncPage({ loadGroups, loadOperations, pause, resume, canManage, loadServers, loadDatabases, createGroup,
  changeShippingPath, removeGroup, addSecondary, folders, realtime }: Props) {
  const [editing, setEditing] = useState<SyncGroup | null>(null);
  const [adding, setAdding] = useState<SyncGroup | null>(null);
  const [removing, setRemoving] = useState<SyncGroup | null>(null);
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
                  {canManage && (
                    <Tooltip title="Adicionar secundário">
                      <IconButton aria-label={`Adicionar secundário a ${g.name}`} onClick={() => setAdding(g)}><AddIcon /></IconButton>
                    </Tooltip>
                  )}
                  {canManage && (
                    <Tooltip title="Editar pastas de entrega">
                      <IconButton aria-label={`Editar ${g.name}`} onClick={() => setEditing(g)}><EditIcon /></IconButton>
                    </Tooltip>
                  )}
                  {canManage && (
                    <Tooltip title="Excluir grupo">
                      <IconButton aria-label={`Excluir ${g.name}`} onClick={() => setRemoving(g)}><DeleteIcon /></IconButton>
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
                          <Typography variant="caption" color="text.secondary" sx={{ fontFamily: 'monospace' }}>
                            {shippingLabel(r.shippingPath, g.members?.find((m) => m.memberId === r.memberId)?.agentEndpoint)}
                          </Typography>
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
        <CreateGroupDialog loadServers={loadServers} loadDatabases={loadDatabases} folders={folders} onClose={() => setCreating(false)}
          onCreate={async (body) => {
            const created = await createGroup(body);
            setCreating(false);
            setNotice({ text: `${created.name} criado. O primário fará o backup completo inicial e enviará aos secundários.`, severity: 'success' });
            await refresh();
          }} />
      )}

      {editing && (
        <EditPathsDialog group={editing} folders={folders} onClose={() => setEditing(null)}
          onSave={async (changes) => {
            for (const c of changes) await changeShippingPath(editing.id, c.memberId, c.path, c.agentEndpoint);
            setEditing(null);
            setNotice({ text: `${editing.name}: pasta de entrega atualizada. O primário reenvia os backups para a pasta nova.`, severity: 'success' });
            await refresh();
          }} />
      )}

      {adding && (
        <AddSecondaryDialog group={adding} loadServers={loadServers} folders={folders} onClose={() => setAdding(null)}
          onAdd={async (body, serverName) => {
            await addSecondary(adding.id, body);
            setAdding(null);
            setNotice({ text: `${serverName} entra como secundário de ${adding.name}. Ele começa pelo último backup completo que o primário já envia.`, severity: 'success' });
            await refresh();
          }} />
      )}

      {removing && (
        <RemoveGroupDialog group={removing} onClose={() => setRemoving(null)}
          onRemove={async (reason) => {
            await removeGroup(removing.id, reason);
            setRemoving(null);
            setNotice({ text: `${removing.name} excluído. Os agentes param de sincronizar esse grupo.`, severity: 'success' });
            await refresh();
          }} />
      )}

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)} anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} variant="filled">{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}

type ShippingMode = 'folder' | 'direct';

/** Como o secundário recebe (SDD §23): pasta compartilhada ou direto do agente do primário por mTLS. */
function shippingLabel(path: string | null | undefined, agentEndpoint: string | null | undefined) {
  return agentEndpoint ? `direto: ${agentEndpoint}` : (path ?? '');
}

const endpointPattern = /^[^\s:]+:\d{1,5}$/;

function EditPathsDialog({ group, folders, onClose, onSave }: {
  group: SyncGroup;
  folders: FolderApi;
  onClose: () => void;
  onSave: (changes: { memberId: string; path: string; agentEndpoint: string | null }[]) => Promise<void>;
}) {
  const members = (group.members ?? []).filter((m) => m.role === 'Secondary');
  const secondaries = members.length > 0
    ? members.map((m) => ({ memberId: m.memberId, serverName: m.serverName, path: m.shippingPath ?? '', endpoint: m.agentEndpoint ?? '' }))
    : [...new Map(group.replicas.map((r) => [r.memberId, { memberId: r.memberId, serverName: r.serverName, path: r.shippingPath, endpoint: '' }])).values()];
  const [paths, setPaths] = useState<Record<string, string>>(Object.fromEntries(secondaries.map((s) => [s.memberId, s.path])));
  const [endpoints, setEndpoints] = useState<Record<string, string>>(Object.fromEntries(secondaries.map((s) => [s.memberId, s.endpoint])));
  const [modes, setModes] = useState<Record<string, ShippingMode>>(
    Object.fromEntries(secondaries.map((s) => [s.memberId, s.endpoint ? 'direct' : 'folder'])));
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const changes = secondaries.flatMap((s): { memberId: string; path: string; agentEndpoint: string | null }[] => {
    const path = (paths[s.memberId] ?? '').trim();
    if (modes[s.memberId] === 'direct') {
      const endpoint = (endpoints[s.memberId] ?? '').trim();
      if (!endpointPattern.test(endpoint) || (endpoint === s.endpoint && path === s.path)) return [];
      return [{ memberId: s.memberId, path: s.endpoint ? path : '', agentEndpoint: endpoint }];
    }
    if (!path || (path === s.path && !s.endpoint)) return [];
    return [{ memberId: s.memberId, path, agentEndpoint: null }];
  });

  const save = async () => {
    setBusy(true); setError(null);
    try { await onSave(changes); } catch (e) { setError(errorText(e)); } finally { setBusy(false); }
  };

  const native = { select: { native: true }, inputLabel: { shrink: true } } as const;
  return (
    <Dialog open onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>Envio dos backups de {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {error && <Alert severity="error">{error}</Alert>}
          <Typography variant="body2" color="text.secondary">
            {`Pasta compartilhada: a pasta de entrada de cada secundário, como ${group.primaryServerName} a enxerga. `
              + 'Direto entre agentes: o agente do primário envia ao agente do secundário por mTLS, sem pasta compartilhada. '
              + 'Depois de salvar, o primário reenvia os backups pelo caminho novo.'}
          </Typography>
          {secondaries.map((s) => (
            <Stack key={s.memberId} spacing={1}>
              <TextField select label={`Forma de envio para ${s.serverName}`} value={modes[s.memberId]} slotProps={native}
                onChange={(e) => setModes((cur) => ({ ...cur, [s.memberId]: e.target.value as ShippingMode }))}>
                <option value="folder">Pasta compartilhada</option>
                <option value="direct">Direto entre agentes (mTLS)</option>
              </TextField>
              {modes[s.memberId] === 'direct'
                ? <TextField label={`Endereço do agente de ${s.serverName}`} value={endpoints[s.memberId] ?? ''}
                    onChange={(e) => setEndpoints((cur) => ({ ...cur, [s.memberId]: e.target.value }))}
                    helperText="host:porta do recebedor do agente (Agent:Peer:Port, normalmente 8444)" />
                : <FolderPicker serverId={group.primaryServerId} serverName={group.primaryServerName}
                    label={`Pasta de entrega para ${s.serverName}`} value={paths[s.memberId] ?? ''} api={folders}
                    onChange={(v) => setPaths((cur) => ({ ...cur, [s.memberId]: v }))} />}
            </Stack>
          ))}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={changes.length === 0 || busy} onClick={() => void save()}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}

function RemoveGroupDialog({ group, onClose, onRemove }: { group: SyncGroup; onClose: () => void; onRemove: (reason: string) => Promise<void> }) {
  const [reason, setReason] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const remove = async () => {
    setBusy(true); setError(null);
    try { await onRemove(reason.trim()); } catch (e) { setError(errorText(e)); } finally { setBusy(false); }
  };
  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Excluir {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {error && <Alert severity="error">{error}</Alert>}
          <Alert severity="warning">
            Os agentes param de enviar e restaurar os bancos deste grupo. As cópias que já estão nos secundários ficam como estão
            (em RESTORING) e podem ser apagadas no SQL Server depois. O histórico e a auditoria continuam guardados.
          </Alert>
          <TextField label="Motivo da exclusão" value={reason} onChange={(e) => setReason(e.target.value)} fullWidth />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button color="error" variant="contained" disabled={reason.trim().length < 3 || busy} onClick={() => void remove()}>Excluir grupo</Button>
      </DialogActions>
    </Dialog>
  );
}

/** SDD §35 (D70): inclui um secundário num grupo existente, sem mexer nos outros. */
function AddSecondaryDialog({ group, loadServers, folders, onClose, onAdd }: {
  group: SyncGroup;
  loadServers: () => Promise<ServerSummary[]>;
  folders: FolderApi;
  onClose: () => void;
  onAdd: (body: SyncSecondary, serverName: string) => Promise<void>;
}) {
  const [servers, setServers] = useState<ServerSummary[]>([]);
  const [server, setServer] = useState('');
  const [mode, setMode] = useState<ShippingMode>('direct');
  const [agentEndpoint, setAgentEndpoint] = useState('');
  const [path, setPath] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const taken = new Set([group.primaryServerId, ...(group.members ?? []).map((m) => m.serverId), ...group.replicas.map((r) => r.serverId)]);
  useEffect(() => { void loadServers().then(setServers).catch((e) => setError(errorText(e))); }, [loadServers]);
  const choose = (id: string) => {
    setServer(id);
    const ip = servers.find((s) => s.id === id)?.privateIp;
    setAgentEndpoint(ip ? `${ip}:8444` : '');
  };

  const name = servers.find((s) => s.id === server)?.name ?? '';
  const valid = server && (mode === 'direct' ? endpointPattern.test(agentEndpoint.trim()) : !!path.trim());
  const submit = async () => {
    setBusy(true);
    setError(null);
    try {
      await onAdd(mode === 'direct'
        ? { serverId: server, shippingPath: '', agentEndpoint: agentEndpoint.trim() }
        : { serverId: server, shippingPath: path.trim() }, name);
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };

  const native = { select: { native: true } } as const;
  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Adicionar secundário a {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {error && <Alert severity="error">{error}</Alert>}
          <Typography variant="body2" color="text.secondary">
            Os secundários atuais continuam como estão. O novo servidor começa pelo último backup completo que o primário já envia
            e depois aplica os logs. O SQL Server dele precisa ser da mesma versão do primário ou mais novo.
          </Typography>
          <TextField select label="Servidor" value={server} onChange={(e) => choose(e.target.value)} slotProps={{ ...native, inputLabel: { shrink: true } }} required>
            <option value="">Selecione</option>
            {servers.filter((s) => !taken.has(s.id)).map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
          </TextField>
          <TextField select label="Forma de envio" value={mode} onChange={(e) => setMode(e.target.value as ShippingMode)}
            slotProps={{ ...native, inputLabel: { shrink: true } }}>
            <option value="direct">Direto entre agentes (mTLS)</option>
            <option value="folder">Pasta compartilhada</option>
          </TextField>
          {mode === 'direct'
            ? <TextField label="Endereço do agente do secundário" value={agentEndpoint} onChange={(e) => setAgentEndpoint(e.target.value)}
                helperText="IP do túnel e porta do recebedor do agente (normalmente 8444)." />
            : <FolderPicker serverId={group.primaryServerId} serverName={group.primaryServerName}
                label="Pasta de entrega (vista pelo primário)" value={path} onChange={setPath} api={folders} />}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={!valid || busy} onClick={() => void submit()}>Adicionar</Button>
      </DialogActions>
    </Dialog>
  );
}

function CreateGroupDialog({ loadServers, loadDatabases, folders, onClose, onCreate }: {
  folders: FolderApi;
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
  const [mode, setMode] = useState<ShippingMode>('folder');
  const [agentEndpoint, setAgentEndpoint] = useState('');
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

  const delivery = mode === 'direct' ? endpointPattern.test(agentEndpoint.trim()) : !!path.trim();
  const valid = name.trim() && primary && secondary && secondary !== primary && selected.length > 0 && delivery;
  const submit = async () => {
    setBusy(true);
    setError(null);
    try {
      await onCreate({
        name: name.trim(), primaryServerId: primary, databases: selected,
        secondaries: [mode === 'direct'
          ? { serverId: secondary, shippingPath: '', agentEndpoint: agentEndpoint.trim() }
          : { serverId: secondary, shippingPath: path.trim() }],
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
          <TextField select label="Forma de envio" value={mode} onChange={(e) => setMode(e.target.value as ShippingMode)}
            slotProps={{ ...native, inputLabel: { shrink: true } }}>
            <option value="folder">Pasta compartilhada</option>
            <option value="direct">Direto entre agentes (mTLS)</option>
          </TextField>
          {mode === 'direct'
            ? <TextField label="Endereço do agente do secundário" value={agentEndpoint} onChange={(e) => setAgentEndpoint(e.target.value)}
                helperText="host:porta do recebedor do agente (Agent:Peer:Port, normalmente 8444). Não precisa de pasta compartilhada." />
            : <FolderPicker serverId={primary} serverName={servers.find((s) => s.id === primary)?.name ?? 'o primário'}
                label="Pasta de entrega (vista pelo primário)" value={path} onChange={setPath} api={folders}
                helperText="Pasta de entrada do secundário como o primário a enxerga. Use Procurar e Testar para não errar." />}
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
