import { useCallback, useEffect, useState, type ReactElement } from 'react';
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
import PlayIcon from '@mui/icons-material/PlayArrowOutlined';
import StopIcon from '@mui/icons-material/StopOutlined';
import DeleteIcon from '@mui/icons-material/DeleteOutlined';
import TextField from '@mui/material/TextField';
import RestartIcon from '@mui/icons-material/RestartAltOutlined';
import LogsIcon from '@mui/icons-material/ArticleOutlined';
import EditIcon from '@mui/icons-material/TuneOutlined';
import LinearProgress from '@mui/material/LinearProgress';
import Stack from '@mui/material/Stack';
import Tab from '@mui/material/Tab';
import Tabs from '@mui/material/Tabs';
import type { Container, ContainerAction, ContainerSettings, DockerResources, DockerStack, Operation, OperationAccepted } from '../api/types';
import { waitForOperation } from '../lib/operations';
import type { RealtimeSource } from '../api/realtime';
import { actionLabels, canRunAction, containerStateLabel, containerStateTone, formatBytes } from '../lib/docker';
import { formatPercent } from '../lib/format';

/** Logs, edição, stacks e volumes/redes (SDD §24). */
export interface DockerTools {
  requestLogs: (id: string, body: { tail: number; sinceMinutes: number | null }) => Promise<OperationAccepted>;
  saveSettings: (id: string, body: ContainerSettings) => Promise<OperationAccepted>;
  requestResources: (serverId: string) => Promise<OperationAccepted>;
  listStacks: () => Promise<DockerStack[]>;
  stackAction: (serverId: string, project: string, action: string) => Promise<OperationAccepted[]>;
  getOperation: (id: string) => Promise<Operation>;
}

interface Props {
  loadContainers: () => Promise<Container[]>;
  runAction: (id: string, action: ContainerAction, idempotencyKey: string) => Promise<OperationAccepted>;
  canOperate: boolean;
  realtime?: RealtimeSource;
  tools?: DockerTools;
  canReadLogs?: boolean;
  pollMs?: number;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

function limits(c: Container): string | null {
  const parts = [c.cpuLimit ? `${c.cpuLimit} CPU` : null, c.memoryLimitBytes ? formatBytes(c.memoryLimitBytes) : null].filter(Boolean);
  return parts.length ? parts.join(' · ') : null;
}

const icons: Record<ContainerAction, ReactElement> = {
  start: <PlayIcon fontSize="small" />,
  stop: <StopIcon fontSize="small" />,
  restart: <RestartIcon fontSize="small" />,
  remove: <DeleteIcon fontSize="small" />,
};

const operationLabels: Record<string, string> = {
  StartContainer: 'Iniciar', StopContainer: 'Parar', RestartContainer: 'Reiniciar', RemoveContainer: 'Remover', UpdateContainer: 'Editar',
};
const quietOperations = ['ContainerLogs', 'ListDockerResources'];

const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`);

export function ContainersPage({ loadContainers, runAction, canOperate, realtime, tools, canReadLogs = false, pollMs = 2000 }: Props) {
  const [tab, setTab] = useState(0);
  const [logsOf, setLogsOf] = useState<Container | null>(null);
  const [editing, setEditing] = useState<Container | null>(null);
  const [containers, setContainers] = useState<Container[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState<{ container: Container; action: ContainerAction } | null>(null);
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' | 'info' } | null>(null);
  const [serverId, setServerId] = useState('');
  const servers = [...new Map((containers ?? []).map((c) => [c.serverId, c.serverName])).entries()].sort((a, b) => a[1].localeCompare(b[1]));
  const visible = containers?.filter((c) => !serverId || c.serverId === serverId) ?? null;

  const refresh = useCallback(async () => {
    try {
      setContainers(await loadContainers());
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [loadContainers]);

  useEffect(() => { void refresh(); }, [refresh]);

  useEffect(() => {
    if (!realtime) return;
    const offContainers = realtime.subscribe('containersChanged', () => void refresh());
    const offOperations = realtime.subscribe('operationChanged', (payload) => {
      const op = payload as Operation;
      if (quietOperations.includes(op.operationType)) return;
      const what = `${operationLabels[op.operationType] ?? op.operationType} ${(op.target ?? '').replace(/^container\//, '')}`;
      if (op.status === 'Succeeded') setNotice({ text: `${what}: concluído.`, severity: 'success' });
      else if (op.status === 'Failed') setNotice({ text: `${what}: falhou (${op.error ?? 'sem detalhes'}).`, severity: 'error' });
      else if (op.status === 'Expired') setNotice({ text: `${what}: expirou antes de o agente executar.`, severity: 'error' });
    });
    return () => { offContainers(); offOperations(); };
  }, [realtime, refresh]);

  const confirm = async () => {
    if (!pending) return;
    const { container, action } = pending;
    setPending(null);
    try {
      await runAction(container.id, action, newKey());
      setNotice({ text: `${actionLabels[action]} enviado para ${container.name}. Aguardando o agente.`, severity: 'info' });
    } catch (e) {
      setNotice({ text: `Não foi possível ${actionLabels[action].toLowerCase()} ${container.name}: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  return (
    <Box>
      <Typography variant="h5" sx={{ fontWeight: 700 }}>Containers</Typography>
      <Typography variant="body1" color="text.secondary" sx={{ mb: 2 }}>Inventário Docker de todos os servidores</Typography>

      {tools && (
        <Tabs value={tab} onChange={(_, v: number) => setTab(v)} sx={{ mb: 2 }}>
          <Tab label="Containers" />
          <Tab label="Stacks" />
          <Tab label="Volumes e redes" />
        </Tabs>
      )}
      {tab === 1 && tools && <StacksTab tools={tools} canOperate={canOperate} onNotice={setNotice} />}
      {tab === 2 && tools && <ResourcesTab tools={tools} servers={servers} pollMs={pollMs} />}
      {tab === 0 && (<>
      <TextField select label="Servidor" size="small" value={serverId} onChange={(e) => setServerId(e.target.value)}
        sx={{ mb: 2, minWidth: 220 }} slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
        <option value="">Todos</option>
        {servers.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
      </TextField>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os containers ({error}).</Alert>}

      <TableContainer component={Paper}>
        <Table size="small" aria-label="containers">
          <TableHead>
            <TableRow>
              <TableCell>Container</TableCell>
              <TableCell>Servidor</TableCell>
              <TableCell>Imagem</TableCell>
              <TableCell>Estado</TableCell>
              <TableCell>Tempo</TableCell>
              <TableCell align="right">CPU</TableCell>
              <TableCell align="right">Memória</TableCell>
              {(canOperate || (tools && canReadLogs)) && <TableCell align="right">Ações</TableCell>}
            </TableRow>
          </TableHead>
          <TableBody>
            {visible?.length === 0 && (
              <TableRow><TableCell colSpan={8}><Typography variant="body2" color="text.secondary">Nenhum container reportado pelos agentes.</Typography></TableCell></TableRow>
            )}
            {visible?.map((c) => (
              <TableRow key={c.id} hover>
                <TableCell>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>{c.name}</Typography>
                  <Typography variant="caption" color="text.secondary" sx={{ fontFamily: 'monospace' }}>{c.shortId}</Typography>
                  {c.composeProject && (
                    <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                      {c.composeService ? `${c.composeProject} / ${c.composeService}` : c.composeProject}
                    </Typography>
                  )}
                </TableCell>
                <TableCell>{c.serverName}</TableCell>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>
                  {c.image}
                  {c.ports && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', fontFamily: 'monospace' }}>{c.ports}</Typography>}
                </TableCell>
                <TableCell>
                  <Chip size="small" variant="outlined" color={containerStateTone(c.state)} label={containerStateLabel(c.state)} />
                  {c.restartLoop && <Chip size="small" color="error" label="Em loop" sx={{ ml: 0.5 }} />}
                </TableCell>
                <TableCell>
                  {c.status ?? '—'}
                  {(c.restartsInWindow ?? 0) > 0 && (
                    <Typography variant="caption" color={c.restartLoop ? 'error' : 'text.secondary'} sx={{ display: 'block' }}>
                      {`${c.restartsInWindow} reinícios em 10 min`}
                    </Typography>
                  )}
                </TableCell>
                <TableCell align="right">{formatPercent(c.cpuPercent)}</TableCell>
                <TableCell align="right">
                  {formatBytes(c.memoryBytes)}
                  {limits(c) && <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>{limits(c)}</Typography>}
                </TableCell>
                {(canOperate || (tools && canReadLogs)) && (
                  <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                    {tools && canReadLogs && (
                      <Tooltip title="Logs">
                        <IconButton size="small" aria-label={`Logs ${c.name}`} onClick={() => setLogsOf(c)}><LogsIcon fontSize="small" /></IconButton>
                      </Tooltip>
                    )}
                    {tools && canOperate && (
                      <Tooltip title="Editar limites e reinício">
                        <IconButton size="small" aria-label={`Editar ${c.name}`} onClick={() => setEditing(c)}><EditIcon fontSize="small" /></IconButton>
                      </Tooltip>
                    )}
                    {canOperate && (['start', 'stop', 'restart', 'remove'] as const).map((a) => (
                      <Tooltip key={a} title={actionLabels[a]}>
                        <span>
                          <IconButton size="small" aria-label={`${actionLabels[a]} ${c.name}`} disabled={!canRunAction(a, c.state)}
                            onClick={() => setPending({ container: c, action: a })}>
                            {icons[a]}
                          </IconButton>
                        </span>
                      </Tooltip>
                    ))}
                  </TableCell>
                )}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>

      </>)}

      {logsOf && tools && <LogsDialog container={logsOf} tools={tools} pollMs={pollMs} onClose={() => setLogsOf(null)} />}
      {editing && tools && (
        <SettingsDialog container={editing} onClose={() => setEditing(null)} onSave={async (body) => {
          await tools.saveSettings(editing.id, body);
          setNotice({ text: `Alteração de ${editing.name} enviada. Aguardando o agente.`, severity: 'info' });
          setEditing(null);
        }} />
      )}

      <Dialog open={pending !== null} onClose={() => setPending(null)}>
        <DialogTitle>{pending ? `${actionLabels[pending.action]} ${pending.container.name}?` : ''}</DialogTitle>
        <DialogContent>
          <DialogContentText>
            {pending ? `O comando será executado pelo agente do servidor ${pending.container.serverName} e registrado na auditoria.` : ''}
            {pending?.action === 'remove' ? ' O container parado é apagado do Docker (sem force). Volumes nomeados ficam. Essa ação não pode ser desfeita.' : ''}
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPending(null)}>Cancelar</Button>
          <Button variant="contained" onClick={() => void confirm()}>Confirmar</Button>
        </DialogActions>
      </Dialog>

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} sx={{ width: '100%' }}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}

const native = { select: { native: true }, inputLabel: { shrink: true } } as const;

function LogsDialog({ container, tools, pollMs, onClose }: { container: Container; tools: DockerTools; pollMs: number; onClose: () => void }) {
  const [tail, setTail] = useState(200);
  const [minutes, setMinutes] = useState('');
  const [text, setText] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async (lines: number, since: string) => {
    setBusy(true); setError(null);
    try {
      const accepted = await tools.requestLogs(container.id, { tail: lines, sinceMinutes: since ? Number(since) : null });
      const op = await waitForOperation(tools.getOperation, accepted.operationId, pollMs);
      if (op.status !== 'Succeeded') throw new Error(op.error ?? `Operação ${op.status}`);
      setText(op.result ?? '');
    } catch (e) { setError(errorText(e)); } finally { setBusy(false); }
  }, [container.id, tools, pollMs]);

  useEffect(() => { void load(200, ''); }, [load]);

  const term = search.trim().toLowerCase();
  const shown = (text ?? '').split('\n').filter((l) => l && (!term || l.toLowerCase().includes(term))).join('\n');

  return (
    <Dialog open onClose={onClose} maxWidth="lg" fullWidth>
      <DialogTitle>Logs de {container.name}</DialogTitle>
      <DialogContent>
        <Stack direction="row" spacing={2} sx={{ mt: 1, mb: 2 }}>
          <TextField select size="small" label="Linhas" value={tail} onChange={(e) => setTail(Number(e.target.value))} slotProps={native}>
            {[200, 500, 2000].map((n) => <option key={n} value={n}>{n}</option>)}
          </TextField>
          <TextField select size="small" label="Período" value={minutes} onChange={(e) => setMinutes(e.target.value)} slotProps={native}>
            <option value="">Tudo</option>
            <option value="15">Últimos 15 min</option>
            <option value="60">Última hora</option>
            <option value="1440">Últimas 24 h</option>
          </TextField>
          <TextField size="small" label="Procurar" value={search} onChange={(e) => setSearch(e.target.value)} sx={{ flex: 1 }} />
          <Button variant="outlined" disabled={busy} onClick={() => void load(tail, minutes)}>Atualizar</Button>
        </Stack>
        {busy && <LinearProgress sx={{ mb: 1 }} />}
        {error && <Alert severity="error" sx={{ mb: 1 }}>{error}</Alert>}
        {text !== null && (
          <Box component="pre" sx={{ m: 0, p: 1.5, bgcolor: 'background.default', borderRadius: 1, maxHeight: '60vh', overflow: 'auto',
            fontSize: 12, whiteSpace: 'pre-wrap', wordBreak: 'break-all' }}>
            {shown || 'Sem linhas para mostrar.'}
          </Box>
        )}
      </DialogContent>
      <DialogActions><Button onClick={onClose}>Fechar</Button></DialogActions>
    </Dialog>
  );
}

const policies = ['no', 'always', 'unless-stopped', 'on-failure'];

function SettingsDialog({ container, onClose, onSave }: {
  container: Container; onClose: () => void; onSave: (body: ContainerSettings) => Promise<void>;
}) {
  const currentMb = container.memoryLimitBytes ? Math.round(container.memoryLimitBytes / (1024 * 1024)) : null;
  const [cpus, setCpus] = useState(container.cpuLimit?.toString() ?? '');
  const [memory, setMemory] = useState(currentMb?.toString() ?? '');
  const [policy, setPolicy] = useState(container.restartPolicy ?? '');
  const [error, setError] = useState<string | null>(null);
  const body: ContainerSettings = {
    cpus: cpus.trim() && Number(cpus) !== (container.cpuLimit ?? null) ? Number(cpus) : null,
    memoryMb: memory.trim() && Number(memory) !== currentMb ? Number(memory) : null,
    restartPolicy: policy && policy !== (container.restartPolicy ?? '') ? policy : null,
  };
  const changed = body.cpus !== null || body.memoryMb !== null || body.restartPolicy !== null;
  const save = async () => {
    setError(null);
    try { await onSave(body); } catch (e) { setError(errorText(e)); }
  };
  const options = policy && !policies.includes(policy) ? [policy, ...policies] : policies;
  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Editar {container.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="text.secondary">
            Vale na hora, sem recriar o container. Campo vazio mantém o valor atual: para tirar um limite é preciso recriar o container.
          </Typography>
          <TextField type="number" label="CPUs" value={cpus} onChange={(e) => setCpus(e.target.value)} helperText="Ex.: 0,5 = meio núcleo"
            slotProps={{ htmlInput: { step: 0.1, min: 0.01, max: 64 } }} />
          <TextField type="number" label="Memória (MB)" value={memory} onChange={(e) => setMemory(e.target.value)}
            helperText="Mínimo 6 MB. O swap fica em 2× a memória." slotProps={{ htmlInput: { min: 6 } }} />
          <TextField select label="Política de reinício" value={policy} onChange={(e) => setPolicy(e.target.value)} slotProps={native}>
            {!policy && <option value="">(atual desconhecida)</option>}
            {options.map((p) => <option key={p} value={p}>{p}</option>)}
          </TextField>
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={!changed} onClick={() => void save()}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}

const stackStates: Record<string, { label: string; color: 'success' | 'warning' | 'default' }> = {
  Running: { label: 'Em execução', color: 'success' },
  Partial: { label: 'Parcial', color: 'warning' },
  Stopped: { label: 'Parada', color: 'default' },
};
const stackActions = [
  { action: 'start', label: 'Iniciar', icon: <PlayIcon fontSize="small" /> },
  { action: 'stop', label: 'Parar', icon: <StopIcon fontSize="small" /> },
  { action: 'restart', label: 'Reiniciar', icon: <RestartIcon fontSize="small" /> },
] as const;

function StacksTab({ tools, canOperate, onNotice }: {
  tools: DockerTools; canOperate: boolean; onNotice: (n: { text: string; severity: 'success' | 'error' | 'info' }) => void;
}) {
  const [stacks, setStacks] = useState<DockerStack[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState<{ stack: DockerStack; action: (typeof stackActions)[number] } | null>(null);
  useEffect(() => { void tools.listStacks().then(setStacks).catch((e) => setError(errorText(e))); }, [tools]);

  const confirm = async () => {
    if (!pending) return;
    const { stack, action } = pending;
    setPending(null);
    try {
      const ops = await tools.stackAction(stack.serverId, stack.project, action.action);
      onNotice({ text: `${action.label} enviado para ${ops.length} container(s) da stack ${stack.project}.`, severity: 'info' });
    } catch (e) { onNotice({ text: `Stack ${stack.project}: ${errorText(e)}`, severity: 'error' }); }
  };

  return (
    <>
      {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
      <TableContainer component={Paper}>
        <Table size="small" aria-label="stacks">
          <TableHead>
            <TableRow>
              <TableCell>Stack (Compose)</TableCell>
              <TableCell>Servidor</TableCell>
              <TableCell>Estado</TableCell>
              <TableCell>Containers</TableCell>
              {canOperate && <TableCell align="right">Ações</TableCell>}
            </TableRow>
          </TableHead>
          <TableBody>
            {stacks?.length === 0 && (
              <TableRow><TableCell colSpan={5}><Typography variant="body2" color="text.secondary">
                Nenhum container com o label com.docker.compose.project.
              </Typography></TableCell></TableRow>
            )}
            {stacks?.map((s) => (
              <TableRow key={`${s.serverId}-${s.project}`} hover>
                <TableCell sx={{ fontWeight: 600 }}>{s.project}</TableCell>
                <TableCell>{s.serverName}</TableCell>
                <TableCell>
                  <Chip size="small" variant="outlined" color={stackStates[s.state]?.color ?? 'default'} label={stackStates[s.state]?.label ?? s.state} />
                </TableCell>
                <TableCell>
                  <Typography variant="body2">{`${s.containers.length} containers`}</Typography>
                  <Typography variant="caption" color="text.secondary">{s.containers.map((c) => c.name).join(', ')}</Typography>
                </TableCell>
                {canOperate && (
                  <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                    {stackActions.map((a) => (
                      <Tooltip key={a.action} title={`${a.label} stack`}>
                        <IconButton size="small" aria-label={`${a.label} stack ${s.project}`} onClick={() => setPending({ stack: s, action: a })}>
                          {a.icon}
                        </IconButton>
                      </Tooltip>
                    ))}
                  </TableCell>
                )}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>
      <Dialog open={pending !== null} onClose={() => setPending(null)}>
        <DialogTitle>{pending ? `${pending.action.label} a stack ${pending.stack.project}?` : ''}</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Cada container da stack que puder receber a ação ganha um comando no agente. Os containers que já estão no estado pedido
            ficam como estão. Tudo fica registrado na auditoria.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPending(null)}>Cancelar</Button>
          <Button variant="contained" onClick={() => void confirm()}>Confirmar</Button>
        </DialogActions>
      </Dialog>
    </>
  );
}

function ResourcesTab({ tools, servers, pollMs }: { tools: DockerTools; servers: [string, string][]; pollMs: number }) {
  const [serverId, setServerId] = useState('');
  const [data, setData] = useState<DockerResources | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const load = async () => {
    setBusy(true); setError(null);
    try {
      const accepted = await tools.requestResources(serverId);
      const op = await waitForOperation(tools.getOperation, accepted.operationId, pollMs);
      if (op.status !== 'Succeeded') throw new Error(op.error ?? `Operação ${op.status}`);
      setData(JSON.parse(op.result ?? '{}') as DockerResources);
    } catch (e) { setError(errorText(e)); } finally { setBusy(false); }
  };
  return (
    <>
      <Stack direction="row" spacing={2} sx={{ mb: 2 }}>
        <TextField select size="small" label="Servidor do Docker" value={serverId} onChange={(e) => setServerId(e.target.value)}
          sx={{ minWidth: 220 }} slotProps={native}>
          <option value="">Selecione</option>
          {servers.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
        </TextField>
        <Button variant="outlined" disabled={!serverId || busy} onClick={() => void load()}>Consultar</Button>
      </Stack>
      {busy && <LinearProgress sx={{ mb: 2 }} />}
      {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
      {data && (
        <Stack spacing={3}>
          <TableContainer component={Paper}>
            <Table size="small" aria-label="volumes">
              <TableHead>
                <TableRow><TableCell>Volume</TableCell><TableCell>Driver</TableCell><TableCell>Ponto de montagem</TableCell><TableCell>Usado por</TableCell></TableRow>
              </TableHead>
              <TableBody>
                {data.volumes.map((v) => (
                  <TableRow key={v.name}>
                    <TableCell sx={{ fontWeight: 600 }}>{v.name}</TableCell>
                    <TableCell>{v.driver ?? '—'}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{v.mountpoint ?? '—'}</TableCell>
                    <TableCell>{v.usedBy.length ? v.usedBy.join(', ') : <Chip size="small" label="sem uso" />}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
          <TableContainer component={Paper}>
            <Table size="small" aria-label="redes">
              <TableHead>
                <TableRow><TableCell>Rede</TableCell><TableCell>Driver</TableCell><TableCell>Sub-rede</TableCell><TableCell>Containers</TableCell></TableRow>
              </TableHead>
              <TableBody>
                {data.networks.map((n) => (
                  <TableRow key={n.name}>
                    <TableCell sx={{ fontWeight: 600 }}>{n.name}</TableCell>
                    <TableCell>{n.driver ?? '—'}</TableCell>
                    <TableCell>{n.subnet ?? '—'}</TableCell>
                    <TableCell>{n.containers.length ? n.containers.join(', ') : '—'}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
        </Stack>
      )}
    </>
  );
}
