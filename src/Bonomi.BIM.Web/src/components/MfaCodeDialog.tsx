import { useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';

/** Pede um código atual do autenticador (SDD §39). O erro do servidor fica no diálogo para tentar de novo. */
export function MfaCodeDialog({ title, text, onConfirm, onClose }: {
  title: string; text: string; onConfirm: (code: string) => Promise<void>; onClose: () => void;
}) {
  const [code, setCode] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setBusy(true);
    try { await onConfirm(code); } catch (err) { setError(err instanceof Error ? err.message : String(err)); setCode(''); } finally { setBusy(false); }
  };
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="xs">
      <form onSubmit={(e) => void submit(e)}>
        <DialogTitle>{title}</DialogTitle>
        <DialogContent>
          <Stack spacing={2}>
            <Typography variant="body2" color="text.secondary">{text}</Typography>
            <TextField autoFocus label="Código do autenticador" value={code} autoComplete="one-time-code"
              helperText="Cada código vale uma vez. Se acabou de usar um, espere o próximo."
              slotProps={{ htmlInput: { inputMode: 'numeric', maxLength: 6 } }} onChange={(e) => setCode(e.target.value.replace(/[^0-9]/g, ''))} />
            {error && <Alert severity="error">{error}</Alert>}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose}>Voltar</Button>
          <Button type="submit" variant="contained" disabled={busy || code.length !== 6}>Confirmar</Button>
        </DialogActions>
      </form>
    </Dialog>
  );
}
