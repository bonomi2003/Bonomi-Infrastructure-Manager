import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import LinearProgress from '@mui/material/LinearProgress';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Typography from '@mui/material/Typography';
import CircleIcon from '@mui/icons-material/Circle';
import type { DashboardSummary, Server } from '../api/types';
import type { RealtimeSource, RealtimeStatus } from '../api/realtime';
import Chip from '@mui/material/Chip';
import { formatPercent, serverStatusLabel, serverStatusTone, serversOnlineLabel, type Tone } from '../lib/format';

interface Props {
  loadSummary: () => Promise<DashboardSummary>;
  environmentLabel: string;
  refreshMs?: number;
  realtime?: RealtimeSource;
}

function Kpi({ label, value, tone, caption }: { label: string; value: string; tone?: Tone; caption?: string }) {
  return (
    <Paper sx={{ p: 2 }}>
      <Typography variant="body2" color="text.secondary">{label}</Typography>
      <Typography variant="h5" sx={{ fontWeight: 700, color: tone ? `${tone}.main` : 'text.primary' }}>{value}</Typography>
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

export function DashboardPage({ loadSummary, environmentLabel, refreshMs = 15000, realtime }: Props) {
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
  }, [loadSummary]);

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
        <Kpi label="Disponibilidade" value="—" tone="success" />
        {/* Disponibilidade e incidentes chegam no sprint 7. */}
        <Kpi label="Incidentes abertos" value="—" />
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
        <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>
          Módulo de sincronização disponível no sprint 5.
        </Typography>
      </Paper>

      <Paper sx={{ p: 2 }}>
        <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>Eventos recentes</Typography>
        <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>Sem eventos.</Typography>
      </Paper>
    </Box>
  );
}
