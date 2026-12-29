import { useState } from 'react';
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
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { ServerSummary, SqlRouting } from '../api/types';

const states: Record<string, { label: string; color: 'success' | 'warning' | 'error' | 'default' }> = {
  Ready: { label: 'Pronto', color: 'success' },
  Waiting: { label: 'Atualizando', color: 'warning' },
  Failed: { label: 'Porta fechada', color: 'error' },
  Offline: { label: 'Sem notícia do agente', color: 'default' },
};

/** Endereço SQL fixo das aplicações (SDD §41): para onde a aplicação aponta e o estado em cada servidor. */
export function SqlRoutingCard({ routing, canChange, onConfigure }: { routing: SqlRouting | null; canChange: boolean; onConfigure: () => void }) {
  if (!routing) return null;
  const on = routing.servers.length > 0;
  return (
    <Paper sx={{ p: 2 }} data-testid="sql-routing">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>Endereço SQL fixo</Typography>
        <Chip size="small" color={on ? 'success' : 'default'} label={on ? 'Ligado' : 'Desligado'} />
        <Box sx={{ flexGrow: 1 }} />
        {canChange && <Button size="small" onClick={onConfigure}>{on ? 'Mudar endereço fixo' : 'Ligar endereço fixo'}</Button>}
      </Stack>
      {!on && (
        <Typography variant="body2" color="text.secondary">
          Desligado: depois de uma troca, a string de conexão das aplicações precisa ser mudada à mão.
        </Typography>
      )}
      {on && (
        <>
          <Typography variant="body2" color="text.secondary">
            Na string de conexão da aplicação, use o servidor <Box component="code" sx={{ fontWeight: 700 }}>{`127.0.0.1,${routing.port}`}</Box>.
            O agente encaminha para o primário atual.
          </Typography>
          <Table size="small" aria-label="servidores de aplicação" sx={{ mt: 1 }}>
            <TableHead><TableRow><TableCell>Servidor</TableCell><TableCell>Estado</TableCell><TableCell>Encaminha para</TableCell><TableCell>Conexões</TableCell><TableCell>Aviso</TableCell></TableRow></TableHead>
            <TableBody>
              {routing.servers.map((s) => {
                const st = states[s.state] ?? { label: s.state, color: 'default' as const };
                const notes = [s.error, s.unreachable.length > 0 ? `Não alcança ${s.unreachable.join(', ')}` : null].filter(Boolean);
                return (
                  <TableRow key={s.serverId}>
                    <TableCell>{s.serverName}</TableCell>
                    <TableCell><Chip size="small" color={st.color} label={st.label} /></TableCell>
                    <TableCell>{s.endpoint ?? '—'}</TableCell>
                    <TableCell>{s.activeConnections}</TableCell>
                    <TableCell sx={{ color: 'error.main' }}>{notes.join('. ')}</TableCell>
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </>
      )}
    </Paper>
  );
}

export function SqlRoutingDialog({ groupName, routing, servers, onSave, onClose }: {
  groupName: string; routing: SqlRouting; servers: ServerSummary[]; onSave: (port: number, serverIds: string[]) => Promise<void>; onClose: () => void;
}) {
  const before = routing.servers.map((s) => s.serverId);
  const [port, setPort] = useState(String(routing.port));
  const [selected, setSelected] = useState<string[]>(before);
  const [confirmed, setConfirmed] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const toggle = (id: string) => { setConfirmed(false); setSelected((s) => (s.includes(id) ? s.filter((x) => x !== id) : [...s, id])); };
  // Tirar um servidor ou mudar a porta fecha a porta que o site está usando.
  const cut = before.length > 0 && (Number(port) !== routing.port ? routing.servers : routing.servers.filter((s) => !selected.includes(s.serverId)));
  const cutting = cut && cut.length > 0;
  const nothing = before.length === 0 && selected.length === 0;
  const save = async () => {
    setError(null);
    try { await onSave(Number(port), selected); } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
  };
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>Endereço SQL fixo de {groupName}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Alert severity="info">
            Ligar só abre a porta em cada servidor. A aplicação muda quando você trocar a string de conexão dela para {`127.0.0.1,${port}`}.
          </Alert>
          <TextField type="number" label="Porta local" value={port} onChange={(e) => { setConfirmed(false); setPort(e.target.value); }}
            slotProps={{ htmlInput: { min: 1024, max: 65535 } }} />
          <FormLabel>Servidores onde a aplicação roda</FormLabel>
          <FormGroup>
            {servers.map((s) => (
              <FormControlLabel key={s.id} control={<Checkbox checked={selected.includes(s.id)} onChange={() => toggle(s.id)} />} label={s.name} />
            ))}
          </FormGroup>
          {cutting && (
            <>
              <Alert severity="warning">
                A porta {routing.port} fecha em {cut.map((s) => s.serverName).join(', ')}. Aplicação que ainda usa esse endereço perde o acesso ao banco na hora.
              </Alert>
              <FormControlLabel control={<Checkbox checked={confirmed} onChange={(e) => setConfirmed(e.target.checked)} />}
                label="Já troquei a string de conexão das aplicações" />
            </>
          )}
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" onClick={() => void save()} disabled={nothing || (!!cutting && !confirmed)}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}
