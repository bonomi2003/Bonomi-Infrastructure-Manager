import { useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogContentText from '@mui/material/DialogContentText';
import DialogTitle from '@mui/material/DialogTitle';
import FormControlLabel from '@mui/material/FormControlLabel';
import LinearProgress from '@mui/material/LinearProgress';
import Radio from '@mui/material/Radio';
import RadioGroup from '@mui/material/RadioGroup';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import OkIcon from '@mui/icons-material/CheckCircleOutlined';
import WarnIcon from '@mui/icons-material/ErrorOutlineOutlined';
import BlockIcon from '@mui/icons-material/BlockOutlined';
import type { Rehearsal, SyncGroup } from '../api/types';
import { formatDateTime } from '../lib/databases';

export interface RehearsalApi {
  rehearseFailover: (groupId: string, targetServerId: string, planned: boolean) => Promise<Rehearsal>;
  listRehearsals: (groupId: string) => Promise<Rehearsal[]>;
}

const statusLabel: Record<string, { label: string; color: 'success' | 'warning' | 'error' }> = {
  Ok: { label: 'Ok', color: 'success' }, Warning: { label: 'Atenção', color: 'warning' }, Blocked: { label: 'Bloqueia', color: 'error' },
};
const icon = (s: string) => (s === 'Ok' ? <OkIcon color="success" /> : s === 'Warning' ? <WarnIcon color="warning" /> : <BlockIcon color="error" />);
const seconds = (s: number) => (s < 120 ? `${s} s` : s < 7200 ? `${Math.round(s / 60)} min` : `${Math.round(s / 3600)} h`);
const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

/** Ensaio guiado de failover (RF113, SDD §26): mostra o que a execução faria, etapa por etapa, sem mudar nada. */
export function RehearsalDialog({ group, api, onClose }: { group: SyncGroup; api: RehearsalApi; onClose: () => void }) {
  const secondaries = (group.members ?? []).filter((m) => m.role === 'Secondary');
  const [target, setTarget] = useState(secondaries[0]?.serverId ?? '');
  const [planned, setPlanned] = useState(true);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<Rehearsal | null>(null);
  const [history, setHistory] = useState<Rehearsal[]>([]);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => { api.listRehearsals(group.id).then(setHistory).catch(() => undefined); }, [api, group.id]);

  const run = async () => {
    setRunning(true);
    setError(null);
    try {
      const r = await api.rehearseFailover(group.id, target, planned);
      setResult(r);
      setHistory((h) => [r, ...h.filter((x) => x.id !== r.id)]);
    } catch (e) {
      setError(errorText(e));
    } finally {
      setRunning(false);
    }
  };

  return (
    <Dialog open onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>{`Ensaiar failover · ${group.name}`}</DialogTitle>
      <DialogContent>
        <DialogContentText sx={{ mb: 2 }}>
          O ensaio roda as mesmas verificações do pedido real e mostra cada etapa que a execução faria.
          Nada foi alterado: nenhum comando vai para os agentes e o grupo continua como está.
        </DialogContentText>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2, alignItems: { sm: 'center' } }}>
          <TextField select size="small" label="Promover" value={target} onChange={(e) => setTarget(e.target.value)} sx={{ minWidth: 180 }}
            slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
            {secondaries.map((m) => <option key={m.serverId} value={m.serverId}>{m.serverName}</option>)}
          </TextField>
          <RadioGroup row value={planned ? 'planned' : 'failover'} onChange={(e) => setPlanned(e.target.value === 'planned')}>
            <FormControlLabel value="planned" control={<Radio size="small" />} label="Troca planejada" />
            <FormControlLabel value="failover" control={<Radio size="small" />} label="Failover (primário caiu)" />
          </RadioGroup>
        </Stack>
        {secondaries.length === 0 && <Alert severity="info">O grupo não tem réplica secundária para promover.</Alert>}
        {running && <LinearProgress sx={{ mb: 2 }} />}
        {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}

        {result && (
          <Box sx={{ mb: 3 }}>
            <Alert severity={result.ready ? 'success' : 'error'} sx={{ mb: 2 }}>
              {result.ready ? 'Pronto: nada impede a operação agora.' : 'Bloqueado: hoje a operação seria recusada.'}
            </Alert>
            <Stack direction="row" spacing={4} sx={{ mb: 2 }} data-testid="estimates">
              <Box>
                <Typography variant="caption" color="text.secondary">RTO estimado</Typography>
                <Typography sx={{ fontWeight: 700 }}>{seconds(result.estimatedRtoSeconds)}</Typography>
                <Typography variant="caption" color="text.secondary">{result.rtoBasis}</Typography>
              </Box>
              <Box>
                <Typography variant="caption" color="text.secondary">Perda estimada (RPO)</Typography>
                <Typography sx={{ fontWeight: 700 }}>{result.planned ? '0 s' : result.estimatedLossSeconds === null ? 'desconhecida' : seconds(result.estimatedLossSeconds)}</Typography>
                {!result.planned && <Typography variant="caption" color="text.secondary">se o primário caísse agora</Typography>}
              </Box>
              <Box>
                <Typography variant="caption" color="text.secondary">Quórum agora</Typography>
                <Typography sx={{ fontWeight: 700 }}>{`${result.quorum.votes}/${result.quorum.required}`}</Typography>
              </Box>
            </Stack>
            <Box component="ol" sx={{ pl: 0, m: 0, listStyle: 'none' }}>
              {result.steps.map((s, i) => (
                <Box component="li" key={s.type} sx={{ display: 'flex', gap: 1.5, py: 1, borderTop: i ? 1 : 0, borderColor: 'divider' }}>
                  {icon(s.status)}
                  <Box sx={{ flexGrow: 1 }}>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                      <Typography sx={{ fontWeight: 600 }}>{`${i + 1}. ${s.title}`}</Typography>
                      <Chip size="small" variant="outlined" color={statusLabel[s.status]?.color ?? 'warning'} label={statusLabel[s.status]?.label ?? s.status} />
                    </Stack>
                    <Typography variant="body2" color="text.secondary">{s.explanation}</Typography>
                  </Box>
                </Box>
              ))}
            </Box>
          </Box>
        )}

        {history.length > 0 && (
          <>
            <Typography variant="subtitle2" sx={{ mb: 1 }}>Ensaios anteriores</Typography>
            <Table size="small" aria-label="ensaios anteriores">
              <TableHead>
                <TableRow>
                  <TableCell>Quando</TableCell>
                  <TableCell>Quem</TableCell>
                  <TableCell>Tipo</TableCell>
                  <TableCell>Alvo</TableCell>
                  <TableCell>Resultado</TableCell>
                  <TableCell align="right">RTO estimado</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {history.map((h) => (
                  <TableRow key={h.id}>
                    <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(h.at)}</TableCell>
                    <TableCell>{h.requestedBy}</TableCell>
                    <TableCell>{h.planned ? 'Troca planejada' : 'Failover'}</TableCell>
                    <TableCell>{h.targetServerName}</TableCell>
                    <TableCell><Chip size="small" variant="outlined" color={h.ready ? 'success' : 'error'} label={h.ready ? 'Pronto' : 'Bloqueado'} /></TableCell>
                    <TableCell align="right">{seconds(h.estimatedRtoSeconds)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        <Button variant="contained" disabled={running || !target} onClick={() => void run()}>Ensaiar</Button>
      </DialogActions>
    </Dialog>
  );
}
