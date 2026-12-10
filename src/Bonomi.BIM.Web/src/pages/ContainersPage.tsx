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
import type { Container, ContainerAction, Operation, OperationAccepted } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { actionLabels, canRunAction, containerStateLabel, containerStateTone, formatBytes } from '../lib/docker';
import { formatPercent } from '../lib/format';

interface Props {
  loadContainers: () => Promise<Container[]>;
  runAction: (id: string, action: ContainerAction, idempotencyKey: string) => Promise<OperationAccepted>;
  canOperate: boolean;
  realtime?: RealtimeSource;
}

const icons: Record<ContainerAction, ReactElement> = {
  start: <PlayIcon fontSize="small" />,
  stop: <StopIcon fontSize="small" />,
  restart: <RestartIcon fontSize="small" />,
  remove: <DeleteIcon fontSize="small" />,
};

const operationLabels: Record<string, string> = { StartContainer: 'Iniciar', StopContainer: 'Parar', RestartContainer: 'Reiniciar', RemoveContainer: 'Remover' };

const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`);

export function ContainersPage({ loadContainers, runAction, canOperate, realtime }: Props) {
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
              {canOperate && <TableCell align="right">Ações</TableCell>}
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
                </TableCell>
                <TableCell>{c.serverName}</TableCell>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{c.image}</TableCell>
                <TableCell><Chip size="small" variant="outlined" color={containerStateTone(c.state)} label={containerStateLabel(c.state)} /></TableCell>
                <TableCell>{c.status ?? '—'}</TableCell>
                <TableCell align="right">{formatPercent(c.cpuPercent)}</TableCell>
                <TableCell align="right">{formatBytes(c.memoryBytes)}</TableCell>
                {canOperate && (
                  <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                    {(['start', 'stop', 'restart', 'remove'] as const).map((a) => (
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
