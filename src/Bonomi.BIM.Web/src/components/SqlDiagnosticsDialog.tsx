import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import LinearProgress from '@mui/material/LinearProgress';
import Stack from '@mui/material/Stack';
import Tab from '@mui/material/Tab';
import Tabs from '@mui/material/Tabs';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import ToggleButton from '@mui/material/ToggleButton';
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup';
import Typography from '@mui/material/Typography';
import type { BlockingSession, DeadlockReport, DiagnosticsKind, Operation, OperationAccepted, QueryOrder, QueryStat } from '../api/types';
import { formatDateTime } from '../lib/databases';

export interface SqlDiagnosticsApi {
  diagnose: (serverId: string, kind: DiagnosticsKind, orderBy?: QueryOrder) => Promise<OperationAccepted>;
  getOperation: (id: string) => Promise<Operation>;
}

interface Props {
  serverId: string;
  serverName: string;
  api: SqlDiagnosticsApi;
  onClose: () => void;
  pollMs?: number;
}

type Result =
  | { kind: 'queries'; queries: QueryStat[] }
  | { kind: 'blocking'; sessions: BlockingSession[] }
  | { kind: 'deadlocks'; deadlocks: DeadlockReport[] };

const FINISHED = ['Succeeded', 'Failed', 'Expired', 'Cancelled'];
const kinds: DiagnosticsKind[] = ['queries', 'blocking', 'deadlocks'];
const mono = { fontFamily: 'monospace', fontSize: 12, whiteSpace: 'pre-wrap', wordBreak: 'break-word', maxWidth: 520 } as const;
const ms = (v: number) => `${Math.round(v).toLocaleString('pt-BR')} ms`;

/** Consultas pesadas, bloqueios e deadlocks de um servidor, pedidos ao agente (SDD §25, D29). */
export function SqlDiagnosticsDialog({ serverId, serverName, api, onClose, pollMs = 2000 }: Props) {
  const [tab, setTab] = useState(0);
  const [orderBy, setOrderBy] = useState<QueryOrder>('cpu');
  const [result, setResult] = useState<Result | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const kind = kinds[tab];

  const load = useCallback(async () => {
    setLoading(true);
    setError(null);
    setResult(null);
    try {
      const accepted = await api.diagnose(serverId, kind, kind === 'queries' ? orderBy : undefined);
      const until = Date.now() + 120_000;
      for (;;) {
        const op = await api.getOperation(accepted.operationId);
        if (FINISHED.includes(op.status)) {
          if (op.status !== 'Succeeded' || !op.result) throw new Error(op.error ?? 'O agente não respondeu a tempo.');
          setResult(JSON.parse(op.result) as Result);
          break;
        }
        if (Date.now() > until) throw new Error('O agente não respondeu a tempo. Ele está online?');
        await new Promise((r) => setTimeout(r, pollMs));
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setLoading(false);
    }
  }, [api, serverId, kind, orderBy, pollMs]);

  useEffect(() => { void load(); }, [load]);

  const shown = result?.kind === kind ? result : null;

  return (
    <Dialog open onClose={onClose} maxWidth="xl" fullWidth>
      <DialogTitle>{`Diagnóstico de ${serverName}`}</DialogTitle>
      <DialogContent>
        <Tabs value={tab} onChange={(_, v: number) => setTab(v)} sx={{ mb: 2 }}>
          <Tab label="Consultas pesadas" />
          <Tab label="Bloqueios" />
          <Tab label="Deadlocks" />
        </Tabs>
        <Stack direction="row" spacing={2} sx={{ mb: 2, alignItems: 'center' }}>
          {kind === 'queries' && (
            <ToggleButtonGroup size="small" exclusive value={orderBy} onChange={(_, v: QueryOrder | null) => v && setOrderBy(v)}>
              <ToggleButton value="cpu">CPU</ToggleButton>
              <ToggleButton value="duration">Duração</ToggleButton>
              <ToggleButton value="reads">Leituras</ToggleButton>
            </ToggleButtonGroup>
          )}
          <Button size="small" onClick={() => void load()} disabled={loading}>Atualizar</Button>
          <Typography variant="caption" color="text.secondary">
            {kind === 'queries' && 'As 20 consultas que mais pesam desde que o plano entrou no cache.'}
            {kind === 'blocking' && 'Quem está bloqueando quem agora. A sessão raiz segura o bloqueio.'}
            {kind === 'deadlocks' && 'Os últimos 20 deadlocks registrados pelo system_health do SQL Server.'}
          </Typography>
        </Stack>
        {loading && <LinearProgress sx={{ mb: 2 }} />}
        {error && <Alert severity="error">{error}</Alert>}

        {shown?.kind === 'queries' && (shown.queries.length === 0
          ? <Typography variant="body2" color="text.secondary">Nenhuma consulta no cache do plano.</Typography>
          : (
            <Table size="small" aria-label="consultas pesadas">
              <TableHead>
                <TableRow>
                  <TableCell>Consulta</TableCell>
                  <TableCell>Banco</TableCell>
                  <TableCell align="right">Execuções</TableCell>
                  <TableCell align="right">CPU total</TableCell>
                  <TableCell align="right">CPU média</TableCell>
                  <TableCell align="right">Duração média</TableCell>
                  <TableCell align="right">Leituras médias</TableCell>
                  <TableCell>Última</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {shown.queries.map((q, i) => (
                  <TableRow key={i}>
                    <TableCell sx={mono}>{q.text}</TableCell>
                    <TableCell>{q.database ?? '—'}</TableCell>
                    <TableCell align="right">{q.executions}</TableCell>
                    <TableCell align="right">{ms(q.totalCpuMs)}</TableCell>
                    <TableCell align="right">{ms(q.avgCpuMs)}</TableCell>
                    <TableCell align="right">{ms(q.avgDurationMs)}</TableCell>
                    <TableCell align="right">{Math.round(q.avgLogicalReads).toLocaleString('pt-BR')}</TableCell>
                    <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(q.lastExecution)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          ))}

        {shown?.kind === 'blocking' && (shown.sessions.length === 0
          ? <Typography variant="body2" color="text.secondary">Nenhum bloqueio agora.</Typography>
          : (
            <Table size="small" aria-label="bloqueios">
              <TableHead>
                <TableRow>
                  <TableCell>Sessão</TableCell>
                  <TableCell>Bloqueada por</TableCell>
                  <TableCell>Banco</TableCell>
                  <TableCell>Login · host · programa</TableCell>
                  <TableCell>Espera</TableCell>
                  <TableCell align="right">Tempo</TableCell>
                  <TableCell>Comando</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {shown.sessions.map((s) => (
                  <TableRow key={s.sessionId}>
                    <TableCell>
                      {s.sessionId}
                      {s.isHeadBlocker && <Chip size="small" color="error" variant="outlined" label="Raiz" sx={{ ml: 1 }} />}
                    </TableCell>
                    <TableCell>{s.blockedBy || '—'}</TableCell>
                    <TableCell>{s.database ?? '—'}</TableCell>
                    <TableCell>{[s.login, s.host, s.program].filter(Boolean).join(' · ')}</TableCell>
                    <TableCell>{s.waitType ?? s.status ?? '—'}</TableCell>
                    <TableCell align="right">{s.blockedBy ? `${s.waitSeconds} s` : '—'}</TableCell>
                    <TableCell sx={mono}>{s.text ?? ''}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          ))}

        {shown?.kind === 'deadlocks' && (shown.deadlocks.length === 0
          ? <Typography variant="body2" color="text.secondary">Nenhum deadlock registrado.</Typography>
          : (
            <Table size="small" aria-label="deadlocks">
              <TableHead>
                <TableRow>
                  <TableCell>Quando</TableCell>
                  <TableCell>Processo</TableCell>
                  <TableCell>Banco</TableCell>
                  <TableCell>Login · host</TableCell>
                  <TableCell>Comando</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {shown.deadlocks.flatMap((d, i) => d.processes.map((p, j) => (
                  <TableRow key={`${i}-${p.id}`}>
                    <TableCell sx={{ whiteSpace: 'nowrap' }}>{j === 0 ? formatDateTime(d.at) : ''}</TableCell>
                    <TableCell>{p.victim ? <Chip size="small" color="warning" variant="outlined" label="Vítima" /> : 'Concluiu'}</TableCell>
                    <TableCell>{p.database ?? '—'}</TableCell>
                    <TableCell>{[p.login, p.host].filter(Boolean).join(' · ')}</TableCell>
                    <TableCell sx={mono}>{p.text ?? ''}</TableCell>
                  </TableRow>
                )))}
              </TableBody>
            </Table>
          ))}
      </DialogContent>
      <DialogActions><Button onClick={onClose}>Fechar</Button></DialogActions>
    </Dialog>
  );
}
