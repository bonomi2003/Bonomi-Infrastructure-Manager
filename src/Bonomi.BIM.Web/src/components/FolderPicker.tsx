import { useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import LinearProgress from '@mui/material/LinearProgress';
import List from '@mui/material/List';
import ListItemButton from '@mui/material/ListItemButton';
import ListItemText from '@mui/material/ListItemText';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { Operation, OperationAccepted } from '../api/types';

export interface FolderApi {
  browseFolders: (serverId: string) => Promise<OperationAccepted>;
  testShippingPath: (serverId: string, path: string) => Promise<OperationAccepted>;
  getOperation: (id: string) => Promise<Operation>;
}

interface FolderNode { name: string; path: string; children: FolderNode[]; error?: string | null }
interface FolderTree { roots: FolderNode[]; truncated: boolean; error?: string | null }

const FINISHED = ['Succeeded', 'Failed', 'Expired', 'Cancelled'];
const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

/** Espera o agente responder (o comando sai no próximo heartbeat, ~10 s). */
async function waitFor(api: FolderApi, id: string, pollMs: number, timeoutMs = 90_000): Promise<Operation> {
  const until = Date.now() + timeoutMs;
  for (;;) {
    const op = await api.getOperation(id);
    if (FINISHED.includes(op.status)) return op;
    if (Date.now() > until) throw new Error('O agente não respondeu a tempo. Ele está online?');
    await new Promise((r) => setTimeout(r, pollMs));
  }
}

interface Props {
  serverId: string;
  serverName: string;
  label: string;
  value: string;
  onChange: (value: string) => void;
  api: FolderApi;
  helperText?: string;
  pollMs?: number;
}

/** Campo de pasta com "Procurar" (lista do agente) e "Testar" (gravação real), SDD §21.5. */
export function FolderPicker({ serverId, serverName, label, value, onChange, api, helperText, pollMs = 2000 }: Props) {
  const [browsing, setBrowsing] = useState(false);
  const [tree, setTree] = useState<FolderTree | null>(null);
  const [browseError, setBrowseError] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [testing, setTesting] = useState(false);
  const [test, setTest] = useState<{ ok: boolean; text: string } | null>(null);

  const browse = async () => {
    setBrowsing(true); setTree(null); setBrowseError(null); setSelected(null);
    try {
      const accepted = await api.browseFolders(serverId);
      const op = await waitFor(api, accepted.operationId, pollMs);
      if (op.status !== 'Succeeded') throw new Error(op.error || `O agente não listou as pastas (${op.status}).`);
      const parsed = JSON.parse(op.result || '{}') as FolderTree;
      setTree({ roots: parsed.roots ?? [], truncated: !!parsed.truncated, error: parsed.error });
    } catch (e) {
      setBrowseError(errorText(e));
    }
  };

  const runTest = async () => {
    setTesting(true); setTest(null);
    try {
      const accepted = await api.testShippingPath(serverId, value.trim());
      const op = await waitFor(api, accepted.operationId, pollMs);
      setTest(op.status === 'Succeeded'
        ? { ok: true, text: `${serverName} conseguiu gravar e apagar um arquivo de teste nesta pasta.` }
        : { ok: false, text: op.error || `Teste não concluído (${op.status}).` });
    } catch (e) {
      setTest({ ok: false, text: errorText(e) });
    } finally {
      setTesting(false);
    }
  };

  const renderNode = (n: FolderNode, depth: number): React.ReactNode => (
    <Box key={n.path}>
      <ListItemButton selected={selected === n.path} onClick={() => setSelected(n.path)} sx={{ pl: 1 + depth * 2, py: 0.25 }} aria-label={n.name}>
        <ListItemText primary={n.name} secondary={n.error ?? undefined}
          slotProps={{ primary: { sx: { fontFamily: 'monospace', fontSize: 13 } }, secondary: { color: 'error' } }} />
      </ListItemButton>
      {n.children.map((c) => renderNode(c, depth + 1))}
    </Box>
  );

  return (
    <Box>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
        <TextField label={label} value={value} required fullWidth onChange={(e) => { onChange(e.target.value); setTest(null); }}
          helperText={helperText} slotProps={{ htmlInput: { style: { fontFamily: 'monospace' } } }} />
        <Button variant="outlined" sx={{ mt: 1 }} disabled={!serverId} onClick={() => void browse()}>Procurar</Button>
        <Button sx={{ mt: 1 }} disabled={!serverId || !value.trim() || testing} onClick={() => void runTest()}>Testar</Button>
      </Stack>
      {testing && <LinearProgress sx={{ mt: 1 }} />}
      {test && <Alert severity={test.ok ? 'success' : 'error'} sx={{ mt: 1 }}>{test.text}</Alert>}

      <Dialog open={browsing} onClose={() => setBrowsing(false)} maxWidth="sm" fullWidth>
        <DialogTitle>Pastas vistas por {serverName}</DialogTitle>
        <DialogContent>
          {!tree && !browseError && (
            <Box>
              <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>Pedindo a lista ao agente…</Typography>
              <LinearProgress />
            </Box>
          )}
          {browseError && <Alert severity="error">{browseError}</Alert>}
          {tree?.error && <Alert severity="warning">{tree.error}</Alert>}
          {tree?.truncated && <Alert severity="info" sx={{ mb: 1 }}>Lista resumida: há pastas demais para mostrar todas.</Alert>}
          {tree && <List dense>{tree.roots.map((r) => renderNode(r, 0))}</List>}
          {tree && !tree.error && (
            <Typography variant="caption" color="text.secondary">
              Só aparecem pastas dentro das raízes configuradas no agente (Agent__SqlServer__ShippingRoots).
            </Typography>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setBrowsing(false)}>Cancelar</Button>
          <Button variant="contained" disabled={!selected} onClick={() => { onChange(selected!); setTest(null); setBrowsing(false); }}>
            Usar esta pasta
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  );
}
