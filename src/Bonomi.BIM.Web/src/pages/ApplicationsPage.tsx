import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import IconButton from '@mui/material/IconButton';
import MenuItem from '@mui/material/MenuItem';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import AddIcon from '@mui/icons-material/Add';
import DeleteIcon from '@mui/icons-material/DeleteOutlineOutlined';
import EditIcon from '@mui/icons-material/EditOutlined';
import HistoryIcon from '@mui/icons-material/HistoryOutlined';
import BuildIcon from '@mui/icons-material/BuildCircleOutlined';
import type { ApplicationSettings, HealthCheck, HealthEndpointInput, MonitoredApplication, Outage, SaveApplication } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatDateTime } from '../lib/databases';
import {
  certificateDaysLeft, endpointKindLabel, formatAvailability, formatDuration, healthLabel, healthTone,
} from '../lib/monitoring';

export interface ApplicationsApi {
  listApplications: () => Promise<MonitoredApplication[]>;
  createApplication: (body: SaveApplication) => Promise<MonitoredApplication>;
  updateApplication: (id: string, body: SaveApplication) => Promise<MonitoredApplication>;
  deleteApplication: (id: string) => Promise<void>;
  listOutages: (id: string) => Promise<Outage[]>;
  listChecks: (id: string) => Promise<HealthCheck[]>;
  scheduleMaintenance: (id: string, startsAt: string, endsAt: string, reason: string) => Promise<MonitoredApplication>;
  endMaintenance: (id: string, windowId: string) => Promise<MonitoredApplication>;
  getApplicationSettings?: () => Promise<ApplicationSettings>;
}

interface Props {
  api: ApplicationsApi;
  canManage: boolean;
  environmentId: string;
  realtime?: RealtimeSource;
  now?: () => Date;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));
const kinds = ['Live', 'Ready', 'Startup', 'Dependencies'];
const emptyEndpoint = (kind = 'Live'): HealthEndpointInput => ({ kind, url: '', expectedStatus: 200, timeoutMs: 5000, slowMs: 1000, intervalSeconds: 15, authHeader: '' });

function ApplicationForm({ initial, environmentId, onSave, onClose }: {
  initial: MonitoredApplication | null; environmentId: string; onSave: (body: SaveApplication) => Promise<void>; onClose: () => void;
}) {
  const [name, setName] = useState(initial?.name ?? '');
  const [description, setDescription] = useState(initial?.description ?? '');
  const [dependencies, setDependencies] = useState(initial?.dependencies.join(', ') ?? '');
  const [endpoints, setEndpoints] = useState<HealthEndpointInput[]>(
    initial?.endpoints.map((e) => ({ kind: e.kind, url: e.url, expectedStatus: e.expectedStatus, timeoutMs: e.timeoutMs, slowMs: e.slowMs,
      intervalSeconds: e.intervalSeconds, authHeader: null })) ?? [emptyEndpoint()]);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  const set = (i: number, patch: Partial<HealthEndpointInput>) => setEndpoints((cur) => cur.map((e, j) => (j === i ? { ...e, ...patch } : e)));

  const submit = async () => {
    if (!name.trim()) { setError('Informe o nome.'); return; }
    if (endpoints.length === 0 || endpoints.some((e) => !e.url.trim())) { setError('Informe a URL de cada endpoint.'); return; }
    setSaving(true);
    try {
      await onSave({
        name: name.trim(), environmentId: initial?.environmentId ?? environmentId, description: description.trim() || null,
        syncGroupId: initial?.syncGroupId ?? null,
        dependencies: dependencies.split(',').map((d) => d.trim()).filter(Boolean),
        endpoints: endpoints.map((e) => ({ ...e, url: e.url.trim(), authHeader: e.authHeader?.trim() ? e.authHeader.trim() : null })),
      });
    } catch (e) {
      setError(errorText(e));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Dialog open onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>{initial ? `Editar ${initial.name}` : 'Nova aplicação'}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          {error && <Alert severity="error">{error}</Alert>}
          <TextField label="Nome" value={name} onChange={(e) => setName(e.target.value)} required />
          <TextField label="Descrição" value={description} onChange={(e) => setDescription(e.target.value)} />
          <TextField label="Dependências (bancos, serviços)" value={dependencies} onChange={(e) => setDependencies(e.target.value)}
            helperText="Separadas por vírgula. Ex.: LabDb, Redis" />
          <Typography variant="subtitle2">Endpoints de health check</Typography>
          {endpoints.map((e, i) => (
            <Stack key={i} direction={{ xs: 'column', md: 'row' }} spacing={1} data-testid="endpoint-row">
              <TextField select label="Tipo" value={e.kind} onChange={(ev) => set(i, { kind: ev.target.value })} sx={{ minWidth: 150 }}>
                {kinds.map((k) => <MenuItem key={k} value={k}>{endpointKindLabel(k)}</MenuItem>)}
              </TextField>
              <TextField label="URL" value={e.url} onChange={(ev) => set(i, { url: ev.target.value })} sx={{ flex: 1 }} placeholder="https://app/health/live" />
              <TextField label="Intervalo (s)" type="number" value={e.intervalSeconds} onChange={(ev) => set(i, { intervalSeconds: Number(ev.target.value) })} sx={{ width: 110 }} />
              <TextField label="Timeout (ms)" type="number" value={e.timeoutMs} onChange={(ev) => set(i, { timeoutMs: Number(ev.target.value) })} sx={{ width: 120 }} />
              <TextField label="Status" type="number" value={e.expectedStatus} onChange={(ev) => set(i, { expectedStatus: Number(ev.target.value) })} sx={{ width: 90 }} />
              <TextField label="Lento (ms)" type="number" value={e.slowMs} onChange={(ev) => set(i, { slowMs: Number(ev.target.value) })} sx={{ width: 110 }} />
              {e.kind === 'Dependencies' && (
                <TextField label="Cabeçalho de autenticação" value={e.authHeader ?? ''} placeholder="Authorization: Bearer ..."
                  onChange={(ev) => set(i, { authHeader: ev.target.value })} sx={{ minWidth: 200 }} />
              )}
              <IconButton aria-label={`remover endpoint ${i + 1}`} onClick={() => setEndpoints((cur) => cur.filter((_, j) => j !== i))}><DeleteIcon /></IconButton>
            </Stack>
          ))}
          <Box>
            <Button startIcon={<AddIcon />} onClick={() => setEndpoints((cur) => [...cur, emptyEndpoint(kinds.find((k) => !cur.some((c) => c.kind === k)) ?? 'Live')])}>
              Adicionar endpoint
            </Button>
          </Box>
          {initial?.endpoints.some((e) => e.hasAuthHeader) && (
            <Typography variant="caption" color="text.secondary">
              O cabeçalho de autenticação salvo não é exibido; preencha de novo para mantê-lo.
            </Typography>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={saving} onClick={() => void submit()}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}

export function ApplicationsPage({ api, canManage, environmentId, realtime, now = () => new Date() }: Props) {
  const [apps, setApps] = useState<MonitoredApplication[] | null>(null);
  const [settings, setSettings] = useState<ApplicationSettings | null>(null);
  useEffect(() => { api.getApplicationSettings?.().then(setSettings).catch(() => undefined); }, [api]);
  const [error, setError] = useState<string | null>(null);
  const [editing, setEditing] = useState<MonitoredApplication | 'new' | null>(null);
  const [history, setHistory] = useState<{ app: MonitoredApplication; outages: Outage[] | null; checks: HealthCheck[] | null } | null>(null);
  const [maintenance, setMaintenance] = useState<MonitoredApplication | null>(null);
  const [minutes, setMinutes] = useState(60);
  const [reason, setReason] = useState('');
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      setApps(await api.listApplications());
      setError(null);
    } catch (e) {
      setError(errorText(e));
    }
  }, [api]);

  useEffect(() => { void refresh(); }, [refresh]);
  useEffect(() => (realtime ? realtime.subscribe('applicationChanged', () => void refresh()) : undefined), [realtime, refresh]);
  useEffect(() => {
    const t = setInterval(() => void refresh(), 15_000);
    return () => clearInterval(t);
  }, [refresh]);

  const save = async (body: SaveApplication) => {
    if (editing === 'new') await api.createApplication(body);
    else if (editing) await api.updateApplication(editing.id, body);
    setNotice({ text: `${body.name} salva.`, severity: 'success' });
    setEditing(null);
    await refresh();
  };

  const remove = async (a: MonitoredApplication) => {
    try {
      await api.deleteApplication(a.id);
      setNotice({ text: `${a.name} removida.`, severity: 'success' });
      await refresh();
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  const openHistory = async (a: MonitoredApplication) => {
    setHistory({ app: a, outages: null, checks: null });
    try {
      const [outages, checks] = await Promise.all([api.listOutages(a.id), api.listChecks(a.id)]);
      setHistory((h) => (h && h.app.id === a.id ? { ...h, outages, checks } : h));
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  const activeWindow = (a: MonitoredApplication) => {
    const t = now().getTime();
    return a.maintenance.find((m) => new Date(m.startsAt).getTime() <= t && new Date(m.endsAt).getTime() > t) ?? null;
  };

  const schedule = async () => {
    if (!maintenance) return;
    const start = now();
    try {
      await api.scheduleMaintenance(maintenance.id, start.toISOString(), new Date(start.getTime() + minutes * 60_000).toISOString(), reason.trim() || 'Manutenção');
      setNotice({ text: `${maintenance.name}: manutenção de ${minutes} min iniciada. Alertas suspensos.`, severity: 'success' });
      setMaintenance(null);
      setReason('');
      await refresh();
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  const endWindow = async (a: MonitoredApplication, windowId: string) => {
    try {
      await api.endMaintenance(a.id, windowId);
      setNotice({ text: `${a.name}: manutenção encerrada.`, severity: 'success' });
      await refresh();
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'flex-start', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="h5" sx={{ fontWeight: 700 }}>Aplicações</Typography>
          <Typography variant="body1" color="text.secondary">Health checks HTTP/HTTPS feitos pelo BIM, disponibilidade e manutenção</Typography>
          {settings && (
            <Typography variant="caption" color="text.secondary">
              {`Resultados brutos guardados por ${settings.healthCheckRetentionDays} dias (Retention:HealthCheckDays). As indisponibilidades ficam sempre.`}
            </Typography>
          )}
        </Box>
        {canManage && <Button variant="contained" startIcon={<AddIcon />} onClick={() => setEditing('new')}>Nova aplicação</Button>}
      </Stack>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar as aplicações ({error}).</Alert>}
      {apps?.length === 0 && (
        <Paper sx={{ p: 3 }}>
          <Typography variant="body2" color="text.secondary">Nenhuma aplicação monitorada. Cadastre os endpoints /health/live e /health/ready.</Typography>
        </Paper>
      )}

      <Stack spacing={2}>
        {apps?.map((a) => {
          const win = activeWindow(a);
          return (
            <Paper key={a.id} sx={{ p: 2.5 }} data-testid="application">
              <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', gap: 2, flexWrap: 'wrap', mb: 1.5 }}>
                <Box>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <Typography variant="h6" sx={{ fontWeight: 700 }}>{a.name}</Typography>
                    <Chip size="small" variant="outlined" color={healthTone(a.health)} label={healthLabel(a.health)} />
                  </Stack>
                  <Typography variant="body2" color="text.secondary">
                    {[a.description, a.dependencies.length ? `Depende de ${a.dependencies.join(', ')}` : null].filter(Boolean).join(' · ') || '—'}
                  </Typography>
                </Box>
                <Stack direction="row" spacing={3} sx={{ alignItems: 'center' }}>
                  <Box sx={{ textAlign: 'right' }}>
                    <Typography variant="caption" color="text.secondary">Disponibilidade 24 h</Typography>
                    <Typography variant="h6" sx={{ fontWeight: 700 }} data-testid="availability">{formatAvailability(a.availability24h)}</Typography>
                  </Box>
                  <Stack direction="row" spacing={0.5}>
                    <Tooltip title="Histórico">
                      <IconButton aria-label={`Histórico de ${a.name}`} onClick={() => void openHistory(a)}><HistoryIcon /></IconButton>
                    </Tooltip>
                    {canManage && (
                      <>
                        <Tooltip title="Manutenção">
                          <IconButton aria-label={`Manutenção de ${a.name}`} onClick={() => setMaintenance(a)}><BuildIcon /></IconButton>
                        </Tooltip>
                        <Tooltip title="Editar">
                          <IconButton aria-label={`Editar ${a.name}`} onClick={() => setEditing(a)}><EditIcon /></IconButton>
                        </Tooltip>
                        <Tooltip title="Excluir">
                          <IconButton aria-label={`Excluir ${a.name}`} onClick={() => void remove(a)}><DeleteIcon /></IconButton>
                        </Tooltip>
                      </>
                    )}
                  </Stack>
                </Stack>
              </Stack>

              {win && (
                <Alert severity="warning" sx={{ mb: 1.5 }}
                  action={canManage ? <Button color="inherit" size="small" onClick={() => void endWindow(a, win.id)}>Encerrar</Button> : undefined}>
                  Em manutenção até {formatDateTime(win.endsAt)} ({win.reason}). Health checks continuam; alertas suspensos.
                </Alert>
              )}

              <Table size="small" aria-label={`endpoints de ${a.name}`}>
                <TableHead>
                  <TableRow>
                    <TableCell>Tipo</TableCell>
                    <TableCell>URL</TableCell>
                    <TableCell>Estado</TableCell>
                    <TableCell align="right">Tempo</TableCell>
                    <TableCell>Última checagem</TableCell>
                    <TableCell>Certificado</TableCell>
                  </TableRow>
                </TableHead>
                <TableBody>
                  {a.endpoints.map((e) => {
                    const days = certificateDaysLeft(e.certificateExpiresAt, now());
                    return (
                      <TableRow key={e.id}>
                        <TableCell>{endpointKindLabel(e.kind)}</TableCell>
                        <TableCell sx={{ fontFamily: 'monospace', fontSize: 12, wordBreak: 'break-all' }}>{e.url}</TableCell>
                        <TableCell>
                          <Chip size="small" variant="outlined" color={healthTone(e.health)} label={healthLabel(e.health)} />
                          {e.lastError && <Typography variant="caption" color="error" sx={{ display: 'block' }}>{e.lastError}</Typography>}
                        </TableCell>
                        <TableCell align="right">{e.lastDurationMs === null ? '—' : `${e.lastDurationMs} ms`}</TableCell>
                        <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(e.lastCheckAt)}</TableCell>
                        <TableCell>
                          {days === null ? '—' : (
                            <Chip size="small" variant="outlined" color={days < 7 ? 'error' : days < 30 ? 'warning' : 'success'}
                              label={days < 0 ? 'Expirado' : `${days} dias`} />
                          )}
                        </TableCell>
                      </TableRow>
                    );
                  })}
                </TableBody>
              </Table>
            </Paper>
          );
        })}
      </Stack>

      {editing && (
        <ApplicationForm initial={editing === 'new' ? null : editing} environmentId={environmentId} onSave={save} onClose={() => setEditing(null)} />
      )}

      <Dialog open={!!maintenance} onClose={() => setMaintenance(null)}>
        <DialogTitle>Manutenção de {maintenance?.name}</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1, minWidth: 320 }}>
            <TextField label="Duração (min)" type="number" value={minutes} onChange={(e) => setMinutes(Number(e.target.value))} />
            <TextField label="Motivo" value={reason} onChange={(e) => setReason(e.target.value)} />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setMaintenance(null)}>Cancelar</Button>
          <Button variant="contained" onClick={() => void schedule()}>Iniciar agora</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={!!history} onClose={() => setHistory(null)} maxWidth="md" fullWidth>
        <DialogTitle>Histórico de {history?.app.name}</DialogTitle>
        <DialogContent>
          <Typography variant="subtitle2" sx={{ mb: 1 }}>Períodos de indisponibilidade (7 dias)</Typography>
          {history?.outages?.length === 0 && <Typography variant="body2" color="text.secondary">Nenhuma indisponibilidade.</Typography>}
          {!!history?.outages?.length && (
            <Table size="small" aria-label="indisponibilidades">
              <TableHead>
                <TableRow><TableCell>Endpoint</TableCell><TableCell>Início</TableCell><TableCell>Fim</TableCell><TableCell>Duração</TableCell><TableCell>Erro</TableCell></TableRow>
              </TableHead>
              <TableBody>
                {history.outages.map((o) => (
                  <TableRow key={`${o.endpointId}-${o.startedAt}`}>
                    <TableCell>{endpointKindLabel(o.kind)}</TableCell>
                    <TableCell>{formatDateTime(o.startedAt)}</TableCell>
                    <TableCell>{o.endedAt ? formatDateTime(o.endedAt) : 'Em andamento'}</TableCell>
                    <TableCell>{formatDuration(o.durationSeconds)}</TableCell>
                    <TableCell>{o.lastError ?? '—'}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
          <Typography variant="subtitle2" sx={{ mt: 2, mb: 1 }}>Últimas checagens</Typography>
          <Table size="small" aria-label="checagens">
            <TableBody>
              {history?.checks?.slice(0, 50).map((c) => (
                <TableRow key={`${c.endpointId}-${c.at}`}>
                  <TableCell>{formatDateTime(c.at)}</TableCell>
                  <TableCell>{endpointKindLabel(history.app.endpoints.find((e) => e.id === c.endpointId)?.kind ?? '')}</TableCell>
                  <TableCell>{c.up ? 'OK' : 'Falha'}</TableCell>
                  <TableCell>{c.statusCode ?? '—'}</TableCell>
                  <TableCell align="right">{c.durationMs} ms</TableCell>
                  <TableCell>{c.error ?? ''}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </DialogContent>
        <DialogActions><Button onClick={() => setHistory(null)}>Fechar</Button></DialogActions>
      </Dialog>

      <Snackbar open={!!notice} autoHideDuration={5000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
