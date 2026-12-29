import { useEffect, useState, type FormEvent } from 'react';
import QRCode from 'qrcode';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';

export function otpauthUri(email: string, sharedKey: string): string {
  const issuer = 'Bonomi BIM';
  const label = `${encodeURIComponent(issuer)}:${encodeURIComponent(email)}`;
  return `otpauth://totp/${label}?secret=${sharedKey.replace(/\s/g, '')}&issuer=${encodeURIComponent(issuer)}&digits=6`;
}

interface Props {
  email: string;
  getSharedKey: () => Promise<string>;
  enable: (code: string) => Promise<{ recoveryCodes: string[] }>;
  onDone: () => void;
  /** Falso quando a pessoa ativa por escolha, em Meus dados. */
  required?: boolean;
}

/** Cadastro obrigatório do autenticador para perfis administrativos (RNF004). */
export function MfaSetupPage({ email, getSharedKey, enable, onDone, required = true }: Props) {
  const [key, setKey] = useState<string | null>(null);
  const [qr, setQr] = useState<string | null>(null);
  const [code, setCode] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [recovery, setRecovery] = useState<string[] | null>(null);

  useEffect(() => {
    getSharedKey().then((k) => {
      setKey(k);
      QRCode.toDataURL(otpauthUri(email, k)).then(setQr).catch(() => setQr(null));
    }).catch(() => setError('Não foi possível obter a chave do autenticador.'));
  }, [email, getSharedKey]);

  async function submit(e: FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      setRecovery((await enable(code)).recoveryCodes);
    } catch {
      setError('Código inválido. Confira o horário do celular e tente novamente.');
    }
  }

  return (
    <Box sx={{ minHeight: '100vh', display: 'grid', placeItems: 'center', bgcolor: 'background.default', p: 2 }}>
      <Paper sx={{ p: 4, width: '100%', maxWidth: 440 }}>
        <Typography variant="h6" sx={{ fontWeight: 700, mb: 1 }}>Configure a autenticação em dois fatores</Typography>
        {recovery ? (
          <Stack spacing={2}>
            <Alert severity="success">Autenticador ativado. Guarde os códigos de recuperação em local seguro.</Alert>
            <Box component="ul" sx={{ fontFamily: 'monospace', columns: 2, m: 0 }}>
              {recovery.map((c) => <li key={c}>{c}</li>)}
            </Box>
            <Button variant="contained" onClick={onDone}>Entrar novamente</Button>
          </Stack>
        ) : (
          <Stack component="form" onSubmit={submit} spacing={2}>
            <Typography variant="body2" color="text.secondary">
              {required && 'Seu perfil é administrativo e exige um segundo fator. '}Escaneie o QR code no Google Authenticator,
              Microsoft Authenticator ou similar, ou digite a chave manualmente.
            </Typography>
            {qr && <Box component="img" src={qr} alt="QR code do autenticador" sx={{ width: 180, alignSelf: 'center', bgcolor: '#fff', p: 1, borderRadius: 1 }} />}
            {key && <Typography sx={{ fontFamily: 'monospace', textAlign: 'center' }}>{key}</Typography>}
            {error && <Alert severity="error">{error}</Alert>}
            <TextField label="Código" required value={code} autoComplete="one-time-code"
              slotProps={{ htmlInput: { inputMode: 'numeric', maxLength: 6 } }}
              onChange={(e) => setCode(e.target.value.replace(/\D/g, ''))} />
            <Button type="submit" variant="contained">Ativar</Button>
          </Stack>
        )}
      </Paper>
    </Box>
  );
}
