import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Stack from '@mui/material/Stack';
import Tab from '@mui/material/Tab';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import Tabs from '@mui/material/Tabs';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import DownloadIcon from '@mui/icons-material/DownloadOutlined';
import type { AlertStateItem, Incident, IncidentMetrics } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatDateTime } from '../lib/databases';
import { formatDuration, incidentLabel, incidentStatusLabel, incidentStatusTone, levelLabel, levelTone } from '../lib/monitoring';

export interface IncidentsApi {
  listIncidents: (status?: 'open' | 'resolved') => Promise<Incident[]>;
  getIncidentMetrics: (days?: number) => Promise<IncidentMetrics>;
  listActiveAlerts: () => Promise<AlertStateItem[]>;
  getIncidentReport: (id: string) => Promise<string>;
  acknowledgeIncident: (id: string) => Promise<Incident>;
  assignIncident: (id: string, assignee: string) => Promise<Incident>;
  addIncidentNote: (id: string, text: string) => Promise<Incident>;
  resolveIncident: (id: string, rootCause: string) => Promise<Incident>;
}

interface Props {
  api: IncidentsApi;
  userEmail: string;
  canManage: boolean;
  realtime?: RealtimeSource;
  /** Para testes: substitui o download do relatório. */
  saveFile?: (name: string, content: string) => void;
}

type Filter = 'open' | 'resolved' | 'all';
const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

function defaultSaveFile(name: string, content: string) {
  const url = URL.createObjectURL(new Blob([content], { type: 'text/markdown;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

function Kpi({ label, value, testId }: { label: string; value: string; testId: string }) {
  return (
    <Paper sx={{ p: 2, minWidth: 150, flex: 1 }}>
      <Typography variant="caption" color="text.secondary">{label}</Typography>
      <Typography variant="h5" sx={{ fontWeight: 700 }} data-testid={testId}>{value}</Typography>
    </Paper>
  );
}

export function IncidentsPage({ api, userEmail, canManage, realtime, saveFile = defaultSaveFile }: Props) {
  const [filter, setFilter] = useState<Filter>('open');
  const [incidents, setIncidents] = useState<Incident[] | null>(null);
  const [metrics, setMetrics] = useState<IncidentMetrics | null>(null);
  const [alerts, setAlerts] = useState<AlertStateItem[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<Incident | null>(null);
  const [note, setNote] = useState('');
  const [rootCause, setRootCause] = useState('');
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      const [list, m, a] = await Promise.all([
        api.listIncidents(filter === 'all' ? undefined : filter), api.getIncidentMetrics(30), api.listActiveAlerts(),
      ]);
      setIncidents(list);
      setMetrics(m);
      setAlerts(a);
      setSelected((s) => (s ? list.find((i) => i.id === s.id) ?? s : s));
      setError(null);
    } catch (e) {
      setError(errorText(e));
    }
  }, [api, filter]);

  useEffect(() => { void refresh(); }, [refresh]);
  useEffect(() => (realtime ? realtime.subscribe('incidentChanged', () => void refresh()) : undefined), [realtime, refresh]);
  useEffect(() => {
    const t = setInterval(() => void refresh(), 15_000);
    return () => clearInterval(t);
  }, [refresh]);

  const act = async (label: string, run: () => Promise<Incident>) => {
    try {
      const updated = await run();
      await refresh();
      setSelected(updated);
      setNotice({ text: `${incidentLabel(updated.number)}: ${label}.`, severity: 'success' });
      return true;
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
      return false;
    }
  };

  const download = async (i: Incident) => {
    try {
      saveFile(`${incidentLabel(i.number)}.md`, await api.getIncidentReport(i.id));
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  return (
    <Box>
      <Box sx={{ mb: 2 }}>
        <Typography variant="h5" sx={{ fontWeight: 700 }}>Incidentes</Typography>
        <Typography variant="body1" color="text.secondary">Alertas agrupados por recurso raiz, linha do tempo e causa raiz</Typography>
      </Box>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os incidentes ({error}).</Alert>}

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2 }}>
        <Kpi label="Abertos" value={metrics ? String(metrics.open) : '—'} testId="kpi-open" />
        <Kpi label="Incidentes (30 dias)" value={metrics ? String(metrics.total) : '—'} testId="kpi-total" />
        <Kpi label="Tempo médio para assumir" value={formatDuration(metrics?.meanTimeToAcknowledgeSeconds)} testId="kpi-mtta" />
        <Kpi label="Tempo médio para resolver" value={formatDuration(metrics?.meanTimeToResolveSeconds)} testId="kpi-mttr" />
      </Stack>

      {alerts.length > 0 && (
        <Paper sx={{ p: 2, mb: 2 }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 700, mb: 1 }}>Alertas ativos</Typography>
          <Table size="small" aria-label="alertas ativos">
            <TableBody>
              {alerts.map((a) => (
                <TableRow key={`${a.ruleKey}-${a.resource}`}>
                  <TableCell><Chip size="small" variant="outlined" color={levelTone(a.level)} label={levelLabel(a.level)} /></TableCell>
                  <TableCell sx={{ fontWeight: 600 }}>{a.rootName}</TableCell>
                  <TableCell>{a.message}</TableCell>
                  <TableCell sx={{ whiteSpace: 'nowrap' }}>desde {formatDateTime(a.since)}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </Paper>
      )}

      <Paper>
        <Tabs value={filter} onChange={(_, v: Filter) => setFilter(v)} sx={{ px: 2 }}>
          <Tab value="open" label="Abertos" />
          <Tab value="resolved" label="Encerrados" />
          <Tab value="all" label="Todos" />
        </Tabs>
        {incidents?.length === 0 && (
          <Typography variant="body2" color="text.secondary" sx={{ p: 3 }}>Nenhum incidente {filter === 'open' ? 'aberto' : 'neste filtro'}.</Typography>
        )}
        {!!incidents?.length && (
          <Table size="small" aria-label="incidentes">
            <TableHead>
              <TableRow>
                <TableCell>Incidente</TableCell>
                <TableCell>Severidade</TableCell>
                <TableCell>Estado</TableCell>
                <TableCell>Aberto em</TableCell>
                <TableCell>Responsável</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {incidents.map((i) => (
                <TableRow key={i.id} hover sx={{ cursor: 'pointer' }} onClick={() => setSelected(i)} data-testid="incident-row">
                  <TableCell>
                    <Typography variant="body2" sx={{ fontWeight: 700 }}>{incidentLabel(i.number)} · {i.title}</Typography>
                    <Typography variant="caption" color="text.secondary">{i.alerts.length} alerta(s)</Typography>
                  </TableCell>
                  <TableCell><Chip size="small" variant="outlined" color={levelTone(i.severity)} label={levelLabel(i.severity)} /></TableCell>
                  <TableCell><Chip size="small" variant="outlined" color={incidentStatusTone(i.status)} label={incidentStatusLabel(i.status)} /></TableCell>
                  <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(i.openedAt)}</TableCell>
                  <TableCell>{i.assignee ?? '—'}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </Paper>

      <Dialog open={!!selected} onClose={() => setSelected(null)} maxWidth="md" fullWidth>
        {selected && (
          <>
            <DialogTitle>
              {incidentLabel(selected.number)} · {selected.title}
              <Stack direction="row" spacing={1} sx={{ mt: 1 }}>
                <Chip size="small" variant="outlined" color={levelTone(selected.severity)} label={levelLabel(selected.severity)} />
                <Chip size="small" variant="outlined" color={incidentStatusTone(selected.status)} label={incidentStatusLabel(selected.status)} />
                {selected.autoResolved && <Chip size="small" variant="outlined" label="Encerrado automaticamente" />}
              </Stack>
            </DialogTitle>
            <DialogContent>
              {selected.rootCause && <Alert severity="info" sx={{ mb: 2 }}>Causa raiz: {selected.rootCause}</Alert>}
              <Typography variant="subtitle2" sx={{ mb: 1 }}>Alertas</Typography>
              <Table size="small" aria-label="alertas do incidente" sx={{ mb: 2 }}>
                <TableBody>
                  {selected.alerts.map((a) => (
                    <TableRow key={`${a.ruleKey}-${a.resource}`}>
                      <TableCell><Chip size="small" variant="outlined" color={levelTone(a.level)} label={levelLabel(a.level)} /></TableCell>
                      <TableCell>{a.message}</TableCell>
                      <TableCell>pico: {levelLabel(a.peakLevel)}</TableCell>
                    </TableRow>
                  ))}
                </TableBody>
              </Table>
              <Typography variant="subtitle2" sx={{ mb: 1 }}>Linha do tempo</Typography>
              <Stack spacing={1} aria-label="linha do tempo" role="list">
                {selected.timeline.map((e, k) => (
                  <Box key={k} role="listitem" sx={{ borderLeft: 2, borderColor: 'divider', pl: 1.5 }}>
                    <Typography variant="caption" color="text.secondary">{formatDateTime(e.at)} · {e.actor}</Typography>
                    <Typography variant="body2">{e.text}</Typography>
                  </Box>
                ))}
              </Stack>

              {canManage && selected.status !== 'Resolved' && (
                <Stack spacing={2} sx={{ mt: 3 }}>
                  <Stack direction="row" spacing={1}>
                    <TextField label="Nota" value={note} onChange={(e) => setNote(e.target.value)} fullWidth size="small" />
                    <Button disabled={!note.trim()} onClick={() => void act('nota adicionada', () => api.addIncidentNote(selected.id, note.trim())).then((ok) => ok && setNote(''))}>
                      Adicionar
                    </Button>
                  </Stack>
                  <Stack direction="row" spacing={1}>
                    <TextField label="Causa raiz" value={rootCause} onChange={(e) => setRootCause(e.target.value)} fullWidth size="small" />
                    <Button color="success" variant="contained" disabled={!rootCause.trim()}
                      onClick={() => void act('encerrado', () => api.resolveIncident(selected.id, rootCause.trim())).then((ok) => ok && setRootCause(''))}>
                      Encerrar
                    </Button>
                  </Stack>
                </Stack>
              )}
            </DialogContent>
            <DialogActions>
              <Button startIcon={<DownloadIcon />} onClick={() => void download(selected)}>Relatório</Button>
              <Box sx={{ flex: 1 }} />
              {canManage && selected.status === 'Open' && (
                <Button onClick={() => void act('assumido', () => api.acknowledgeIncident(selected.id))}>Assumir</Button>
              )}
              {canManage && selected.status !== 'Resolved' && selected.assignee !== userEmail && (
                <Button onClick={() => void act('atribuído a você', () => api.assignIncident(selected.id, userEmail))}>Atribuir a mim</Button>
              )}
              <Button onClick={() => setSelected(null)}>Fechar</Button>
            </DialogActions>
          </>
        )}
      </Dialog>

      <Snackbar open={!!notice} autoHideDuration={5000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
