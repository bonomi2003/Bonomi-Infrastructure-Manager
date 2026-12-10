import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import LinearProgress from '@mui/material/LinearProgress';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { OperationAccepted, PointInTimePlan, PointInTimeRequest, PointInTimeRestore, RecoveryWindow } from '../api/types';
import { formatBytes } from '../lib/docker';
import { formatDateTime, formatDuration } from '../lib/databases';

export interface PointInTimeApi {
  getRecoveryWindow: (databaseId: string) => Promise<RecoveryWindow>;
  previewPointInTime: (databaseId: string, body: PointInTimeRequest) => Promise<PointInTimePlan>;
  requestPointInTime: (databaseId: string, body: PointInTimeRequest, idempotencyKey: string) => Promise<OperationAccepted>;
  listPointInTimeRestores: (databaseId: string) => Promise<PointInTimeRestore[]>;
}

interface Props {
  database: { id: string; name: string };
  api: PointInTimeApi;
  canRestore: boolean;
  onClose: () => void;
  onNotice: (text: string, severity: 'success' | 'error' | 'info') => void;
  /** Incrementado pelo tempo real quando uma restauração muda de estado. */
  refreshKey?: number;
}

const typeLabel: Record<string, string> = { Full: 'Completo', Monthly: 'Mensal', Differential: 'Diferencial', TransactionLog: 'Log' };
const statusLabel: Record<string, { label: string; color: 'success' | 'error' | 'info' | 'warning' }> = {
  Succeeded: { label: 'Concluída', color: 'success' }, Failed: { label: 'Falhou', color: 'error' }, Expired: { label: 'Expirada', color: 'warning' },
  Pending: { label: 'Aguardando', color: 'info' }, Dispatched: { label: 'Restaurando', color: 'info' }, Running: { label: 'Restaurando', color: 'info' },
};

/** ISO (UTC) → valor do campo datetime-local no fuso do navegador, com segundos. */
export function toLocalInput(iso: string): string {
  const d = new Date(iso);
  const p = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}

const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`);

/** Restauração a ponto no tempo em banco novo (RF074, SDD §20.5). */
export function PointInTimeDialog({ database, api, canRestore, onClose, onNotice, refreshKey = 0 }: Props) {
  const [window, setWindow] = useState<RecoveryWindow | null>(null);
  const [history, setHistory] = useState<PointInTimeRestore[] | null>(null);
  const [when, setWhen] = useState('');
  const [target, setTarget] = useState('');
  const [plan, setPlan] = useState<PointInTimePlan | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const loadHistory = useCallback(async () => {
    try { setHistory(await api.listPointInTimeRestores(database.id)); } catch { setHistory([]); }
  }, [api, database.id]);

  useEffect(() => {
    let live = true;
    api.getRecoveryWindow(database.id)
      .then((w) => {
        if (!live) return;
        setWindow(w);
        if (w.latest) setWhen(toLocalInput(w.latest));
      })
      .catch((e) => live && setError(e instanceof Error ? e.message : String(e)));
    return () => { live = false; };
  }, [api, database.id]);

  useEffect(() => { void loadHistory(); }, [loadHistory, refreshKey]);

  const body = (): PointInTimeRequest => ({ pointInTime: new Date(when).toISOString(), targetDatabase: target.trim() || null });

  const preview = async () => {
    setBusy(true);
    setError(null);
    setPlan(null);
    try { setPlan(await api.previewPointInTime(database.id, body())); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(false); }
  };

  const restore = async () => {
    if (!plan) return;
    setBusy(true);
    setError(null);
    try {
      await api.requestPointInTime(database.id, { pointInTime: plan.pointInTime, targetDatabase: plan.targetDatabase }, newKey());
      onNotice(`Restauração de ${database.name} em ${plan.targetDatabase} solicitada. O banco de origem não é alterado.`, 'info');
      setPlan(null);
      await loadHistory();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open onClose={onClose} maxWidth="lg" fullWidth>
      <DialogTitle>{`Restaurar ${database.name} a um ponto no tempo`}</DialogTitle>
      <DialogContent>
        <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
          O agente cria um banco novo no mesmo servidor, como o banco estava no momento escolhido, e roda DBCC CHECKDB.
          O banco de origem não é alterado. Apague a cópia quando não precisar mais dela.
        </Typography>
        {!window && !error && <LinearProgress sx={{ mb: 2 }} />}
        {window && (
          <Alert severity={window.latest ? 'info' : 'warning'} sx={{ mb: 2 }}>
            {window.latest
              ? `Recuperável de ${formatDateTime(window.earliest)} até ${formatDateTime(window.latest)}.`
              : 'Ainda não há backup completo verificado deste banco.'}
          </Alert>
        )}

        {canRestore && window?.latest && (
          <Box sx={{ display: 'flex', gap: 2, flexWrap: 'wrap', alignItems: 'flex-start', mb: 2 }}>
            <TextField label="Data e hora" type="datetime-local" size="small" value={when} onChange={(e) => { setWhen(e.target.value); setPlan(null); }}
              slotProps={{ inputLabel: { shrink: true }, htmlInput: { step: 1 } }} helperText="No fuso deste navegador" />
            <TextField label="Nome do banco novo" size="small" value={target} placeholder={plan?.targetDatabase ?? 'sugerido pelo BIM'}
              onChange={(e) => { setTarget(e.target.value); setPlan(null); }} helperText="Letras, números, _ ou -" sx={{ minWidth: 300 }} />
            <Button variant="outlined" disabled={!when || busy} onClick={() => void preview()}>Pré-visualizar</Button>
          </Box>
        )}

        {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}

        {plan && (
          <Box sx={{ mb: 3 }}>
            <Typography variant="subtitle2" sx={{ mb: 1 }}>
              {`Banco novo: ${plan.targetDatabase} · ${plan.files.length} arquivo(s), ${formatBytes(plan.totalBytes)}`}
              {plan.usesStopAt ? ` · para em ${formatDateTime(plan.pointInTime)}` : ''}
            </Typography>
            <Table size="small" aria-label="plano">
              <TableHead>
                <TableRow><TableCell>Arquivo</TableCell><TableCell>Tipo</TableCell><TableCell>Concluído</TableCell><TableCell align="right">Tamanho</TableCell></TableRow>
              </TableHead>
              <TableBody>
                {plan.files.map((f) => (
                  <TableRow key={f.fileName}>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{f.fileName}</TableCell>
                    <TableCell>{typeLabel[f.type] ?? f.type}</TableCell>
                    <TableCell>{formatDateTime(f.finishedAt)}</TableCell>
                    <TableCell align="right">{formatBytes(f.sizeBytes)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </Box>
        )}

        <Typography variant="subtitle2" sx={{ mb: 1 }}>Restaurações anteriores</Typography>
        {history === null && <LinearProgress />}
        {history?.length === 0 && <Typography variant="body2" color="text.secondary">Nenhuma restauração ainda.</Typography>}
        {!!history?.length && (
          <Table size="small" aria-label="restaurações">
            <TableHead>
              <TableRow>
                <TableCell>Pedido</TableCell><TableCell>Situação</TableCell><TableCell>Ponto</TableCell><TableCell>Banco novo</TableCell>
                <TableCell>CHECKDB</TableCell><TableCell align="right">Linhas</TableCell><TableCell align="right">Duração</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {history.map((h) => (
                <TableRow key={h.id}>
                  <TableCell>
                    {formatDateTime(h.requestedAt)}
                    <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>{h.requestedBy ?? ''}</Typography>
                  </TableCell>
                  <TableCell>
                    <Chip size="small" variant="outlined" label={statusLabel[h.status]?.label ?? h.status} color={statusLabel[h.status]?.color ?? 'info'} />
                    {h.error && <Typography variant="caption" color="error" sx={{ display: 'block' }}>{h.error}</Typography>}
                  </TableCell>
                  <TableCell>{formatDateTime(h.pointInTime)}</TableCell>
                  <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{h.targetDatabase ?? '—'}</TableCell>
                  <TableCell>{h.checkDb ?? '—'}</TableCell>
                  <TableCell align="right">{h.rows ?? '—'}</TableCell>
                  <TableCell align="right">{h.durationMs === null ? '—' : formatDuration(h.durationMs / 1000)}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        {canRestore && plan && (
          <Button variant="contained" color="warning" disabled={busy} onClick={() => void restore()}>Restaurar em banco novo</Button>
        )}
      </DialogActions>
    </Dialog>
  );
}
