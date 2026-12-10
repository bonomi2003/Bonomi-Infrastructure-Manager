import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import LinearProgress from '@mui/material/LinearProgress';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Typography from '@mui/material/Typography';
import CircleIcon from '@mui/icons-material/Circle';
import type { DashboardSummary, Incident, MonitoredApplication, Server, SyncGroup } from '../api/types';
import { formatLag, syncStateLabel, syncStateTone } from '../lib/sync';
import { formatDateTime } from '../lib/databases';
import type { RealtimeSource, RealtimeStatus } from '../api/realtime';
import Chip from '@mui/material/Chip';
import { formatPercent, serverStatusLabel, serverStatusTone, serversOnlineLabel, type Tone } from '../lib/format';

interface Props {
  loadSummary: () => Promise<DashboardSummary>;
  environmentLabel: string;
  refreshMs?: number;
  realtime?: RealtimeSource;
  loadSyncGroups?: () => Promise<SyncGroup[]>;
  loadApplications?: () => Promise<MonitoredApplication[]>;
  loadIncidents?: () => Promise<Incident[]>;
}

function Kpi({ label, value, tone, caption, testId }: { label: string; value: string; tone?: Tone; caption?: string; testId?: string }) {
  return (
    <Paper sx={{ p: 2 }}>
      <Typography variant="body2" color="text.secondary">{label}</Typography>
      <Typography variant="h5" data-testid={testId} sx={{ fontWeight: 700, color: tone ? `${tone}.main` : 'text.primary' }}>{value}</Typography>
      {caption && <Typography variant="caption" color="text.secondary">{caption}</Typography>}
    </Paper>
  );
}

function UsageBar({ label, value, color }: { label: string; value?: number | null; color: 'info' | 'success' }) {
  return (
    <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
      <Typography variant="caption" color="text.secondary" sx={{ width: 32 }}>{label}</Typography>
      <LinearProgress variant="determinate" value={Math.min(100, Math.max(0, value ?? 0))} color={color}
        sx={{ flexGrow: 1, height: 4, borderRadius: 2 }} />
      <Typography variant="caption" sx={{ width: 36, textAlign: 'right' }}>{formatPercent(value)}</Typography>
    </Stack>
  );
}

function ServerRow({ server }: { server: Server }) {
  const tone = serverStatusTone(server.status);
  return (
    <Box sx={{ py: 1.5, borderBottom: 1, borderColor: 'divider', '&:last-child': { borderBottom: 0 } }}>
      <Stack direction="row" sx={{ alignItems: 'center', mb: 0.5 }}>
        <CircleIcon sx={{ fontSize: 8, mr: 1 }} color={tone} />
        <Typography variant="body2" sx={{ flexGrow: 1, fontWeight: 600 }}>{server.name}</Typography>
        <Typography variant="caption" color="text.secondary">{serverStatusLabel(server.status)}</Typography>
      </Stack>
      <UsageBar label="CPU" value={server.metrics?.cpuPercent} color="info" />
      <UsageBar label="RAM" value={server.metrics?.memoryPercent} color="success" />
    </Box>
  );
}

export function DashboardPage({ loadSummary, environmentLabel, refreshMs = 15000, realtime, loadSyncGroups, loadApplications, loadIncidents }: Props) {
  const [groups, setGroups] = useState<SyncGroup[] | null>(null);
  const [apps, setApps] = useState<MonitoredApplication[] | null>(null);
  const [incidents, setIncidents] = useState<Incident[] | null>(null);
  const [summary, setSummary] = useState<DashboardSummary | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [live, setLive] = useState<RealtimeStatus>(() => realtime?.status() ?? 'disconnected');

  const refresh = useCallback(async () => {
    try {
      setSummary(await loadSummary());
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
    // Cada bloco é independente: uma falha (ou falta de permissão) não derruba o painel.
    if (loadSyncGroups) void loadSyncGroups().then(setGroups).catch(() => setGroups(null));
    if (loadApplications) void loadApplications().then(setApps).catch(() => setApps(null));
    if (loadIncidents) void loadIncidents().then(setIncidents).catch(() => setIncidents(null));
  }, [loadSummary, loadSyncGroups, loadApplications, loadIncidents]);

  const serverIds = new Set(summary?.servers.map((s) => s.id) ?? []);
  const visibleGroups = groups?.filter((g) => !summary || serverIds.has(g.primaryServerId)) ?? null;
  const measured = apps?.filter((a) => a.availability24h !== null && a.availability24h !== undefined) ?? [];
  const availability = measured.length ? measured.reduce((n, a) => n + (a.availability24h ?? 0), 0) / measured.length : null;
  const open = incidents?.filter((i) => i.status !== 'Resolved') ?? null;
  const critical = open?.filter((i) => i.severity === 'Critical').length ?? 0;

  useEffect(() => {
    void refresh();
    const id = setInterval(() => void refresh(), refreshMs);
    return () => clearInterval(id);
  }, [refresh, refreshMs]);

  // Tempo real (RF010): cada evento recarrega o resumo; o polling acima fica como reserva.
  useEffect(() => {
    if (!realtime) return;
    const offs = [
      realtime.subscribe('serverChanged', () => void refresh()),
      realtime.subscribe('containersChanged', () => void refresh()),
      realtime.subscribe('syncChanged', () => void refresh()),
      realtime.onStatus(setLive),
    ];
    setLive(realtime.status());
    return () => offs.forEach((off) => off());
  }, [realtime, refresh]);

  return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Typography variant="h5" sx={{ fontWeight: 700 }}>Visão geral</Typography>
        {realtime && (
          <Chip size="small" variant="outlined" color={live === 'connected' ? 'success' : 'default'}
            label={live === 'connected' ? 'Ao vivo' : live === 'connecting' ? 'Conectando…' : 'Atualização periódica'} />
        )}
      </Box>
      <Typography variant="body1" color="text.secondary" sx={{ mb: 2 }}>{environmentLabel}</Typography>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os indicadores ({error}).</Alert>}

      <Box sx={{ display: 'grid', gap: 1.5, gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, mb: 1.5 }}>
        <Kpi label="Servidores online"
          value={summary ? serversOnlineLabel(summary.serversOnline, summary.serversTotal) : '—'}
          tone={summary && summary.serversOnline === summary.serversTotal ? 'success' : 'warning'} />
        <Kpi label="Containers ativos" value={summary?.containersRunning !== undefined ? String(summary.containersRunning) : '—'} tone="info"
          caption={summary?.containersStopped !== undefined ? `${summary.containersStopped} parados` : undefined} />
        <Kpi label="Disponibilidade (24 h)" value={availability === null ? '—' : formatPercent(availability)}
          tone={availability === null ? undefined : availability >= 99 ? 'success' : 'warning'}
          caption={apps ? `${measured.length} de ${apps.length} aplicações medidas` : undefined} />
        <Kpi label="Incidentes abertos" value={open ? String(open.length) : '—'} testId="kpi-incidents"
          tone={open && open.length > 0 ? (critical > 0 ? 'error' : 'warning') : open ? 'success' : undefined}
          caption={open && critical > 0 ? `${critical} críticos` : undefined} />
      </Box>

      <Paper sx={{ p: 2, mb: 1.5 }}>
        <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>Infraestrutura</Typography>
        {summary?.servers.length === 0 && (
          <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>Nenhum servidor cadastrado.</Typography>
        )}
        {summary?.servers.map((s) => <ServerRow key={s.id} server={s} />)}
      </Paper>

      <Paper sx={{ p: 2, mb: 1.5 }}>
        <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>Sincronização SQL</Typography>
        {visibleGroups?.length === 0 && (
          <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>Nenhum grupo de sincronização neste ambiente.</Typography>
        )}
        {visibleGroups?.map((g) => (
          <Stack key={g.id} direction="row" spacing={1} sx={{ alignItems: 'center', py: 1, borderBottom: 1, borderColor: 'divider', '&:last-child': { borderBottom: 0 } }}>
            <Box sx={{ flexGrow: 1 }}>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>{g.name}</Typography>
              <Typography variant="caption" color="text.secondary">
                {`${g.primaryServerName} → ${[...new Set(g.replicas.map((r) => r.serverName))].join(', ')}`}
              </Typography>
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>{g.databases.join(', ')}</Typography>
            </Box>
            <Typography variant="caption" color="text.secondary">{`atraso ${formatLag(g.maxLagSeconds)}`}</Typography>
            <Chip size="small" variant="outlined" color={syncStateTone(g.state)} label={syncStateLabel(g.state)} />
          </Stack>
        ))}
        {!loadSyncGroups && <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>—</Typography>}
      </Paper>

      <Paper sx={{ p: 2 }}>
        <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>Incidentes recentes</Typography>
        {(!incidents || incidents.length === 0) && <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>Sem incidentes.</Typography>}
        {incidents?.slice(0, 5).map((i) => (
          <Stack key={i.id} direction="row" spacing={1} sx={{ alignItems: 'center', py: 0.75 }}>
            <CircleIcon sx={{ fontSize: 8 }} color={i.status === 'Resolved' ? 'disabled' : i.severity === 'Critical' ? 'error' : 'warning'} />
            <Typography variant="body2" sx={{ flexGrow: 1 }}>{`#${i.number} ${i.title}`}</Typography>
            <Typography variant="caption" color="text.secondary">{i.status === 'Resolved' ? 'resolvido' : formatDateTime(i.openedAt)}</Typography>
          </Stack>
        ))}
      </Paper>
    </Box>
  );
}
