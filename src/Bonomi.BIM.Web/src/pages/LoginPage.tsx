import { useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import LayersIcon from '@mui/icons-material/LayersOutlined';
import type { LoginResult } from '../api/types';

interface Props {
  login: (email: string, password: string, twoFactorCode?: string) => Promise<LoginResult>;
  onLoggedIn: (accessToken: string) => void;
  /** Aviso depois de trocar e-mail, senha ou MFA (SDD §40). */
  notice?: string | null;
}

export function LoginPage({ login, onLoggedIn, notice }: Props) {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [code, setCode] = useState('');
  const [needsCode, setNeedsCode] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(e: FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await login(email, password, needsCode ? code : undefined);
      if (r.status === 'ok') onLoggedIn(r.accessToken);
      else if (r.status === 'requiresTwoFactor') {
        if (needsCode) setError('Código do autenticador inválido.');
        setNeedsCode(true);
      } else setError('E-mail ou senha inválidos.');
    } catch {
      setError('Não foi possível conectar à API.');
    } finally {
      setBusy(false);
    }
  }

  return (
    <Box sx={{ minHeight: '100vh', display: 'grid', placeItems: 'center', bgcolor: 'background.default', p: 2 }}>
      <Paper component="form" onSubmit={submit} sx={{ p: 4, width: '100%', maxWidth: 380 }}>
        <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center', mb: 3 }}>
          <LayersIcon color="primary" />
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 700, lineHeight: 1.1 }}>BONOMI</Typography>
            <Typography variant="caption" color="text.secondary">Infrastructure Manager</Typography>
          </Box>
        </Stack>
        <Stack spacing={2}>
          {notice && !error && <Alert severity="success">{notice}</Alert>}
          {error && <Alert severity="error">{error}</Alert>}
          <TextField label="E-mail" type="email" autoComplete="username" required value={email}
            onChange={(e) => setEmail(e.target.value)} disabled={needsCode} />
          <TextField label="Senha" type="password" autoComplete="current-password" required value={password}
            onChange={(e) => setPassword(e.target.value)} disabled={needsCode} />
          {needsCode && (
            <TextField label="Código do autenticador" autoFocus required value={code} autoComplete="one-time-code"
              slotProps={{ htmlInput: { inputMode: 'numeric', maxLength: 6 } }}
              onChange={(e) => setCode(e.target.value.replace(/\D/g, ''))} />
          )}
          <Button type="submit" variant="contained" disabled={busy}>Entrar</Button>
        </Stack>
      </Paper>
    </Box>
  );
}
