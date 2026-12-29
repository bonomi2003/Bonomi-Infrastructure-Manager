import { useState, type FormEvent, type ReactNode } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { CurrentUser } from '../api/types';
import { isStrongPassword, PASSWORD_RULE, roleLabel } from '../lib/users';

export interface ProfileApi {
  updateMyName: (displayName: string | null) => Promise<void>;
  changeMyEmail: (newEmail: string, currentPassword: string) => Promise<void>;
  changeMyPassword: (currentPassword: string, newPassword: string) => Promise<void>;
  resetMyMfa: (currentPassword: string, code: string) => Promise<void>;
}

interface Props {
  api: ProfileApi;
  user: CurrentUser;
  onChanged: () => void;
  /** O servidor encerra as sessões ao trocar e-mail, senha ou MFA: volta ao login com o aviso. */
  onSessionEnded: (message: string) => void;
  onSetupMfa: () => void;
}

function Section({ title, hint, button, disabled, onSubmit, children }: {
  title: string; hint?: string; button: string; disabled: boolean; onSubmit: () => Promise<string | void>; children: ReactNode;
}) {
  const [error, setError] = useState<string | null>(null);
  const [ok, setOk] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setOk(null);
    setBusy(true);
    try { setOk((await onSubmit()) || null); } catch (err) { setError(err instanceof Error ? err.message : String(err)); } finally { setBusy(false); }
  };
  return (
    <Paper component="form" sx={{ p: 2 }} onSubmit={(e) => void submit(e as unknown as FormEvent)}>
      <Stack spacing={2}>
        <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{title}</Typography>
        {hint && <Typography variant="body2" color="text.secondary">{hint}</Typography>}
        {children}
        {error && <Alert severity="error">{error}</Alert>}
        {ok && <Alert severity="success">{ok}</Alert>}
        <Button type="submit" variant="contained" disabled={busy || disabled} sx={{ alignSelf: 'flex-start' }}>{button}</Button>
      </Stack>
    </Paper>
  );
}

/** Meus dados (SDD §40, D82). */
export function ProfilePage({ api, user, onChanged, onSessionEnded, onSetupMfa }: Props) {
  const [name, setName] = useState(user.displayName ?? '');
  const [email, setEmail] = useState('');
  const [emailPassword, setEmailPassword] = useState('');
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [repeat, setRepeat] = useState('');
  const [mfaPassword, setMfaPassword] = useState('');
  const [code, setCode] = useState('');

  return (
    <Stack spacing={2} sx={{ maxWidth: 640 }}>
      <Typography variant="h5" sx={{ fontWeight: 700 }}>Meus dados</Typography>
      <Paper sx={{ p: 2 }}>
        <Typography variant="body2" color="text.secondary">Login</Typography>
        <Typography sx={{ fontWeight: 600, mb: 1 }}>{user.email}</Typography>
        <Stack direction="row" sx={{ gap: 0.5, flexWrap: 'wrap' }}>{user.roles.map((r) => <Chip key={r} size="small" label={roleLabel(r)} />)}</Stack>
      </Paper>

      <Section title="Nome" button="Salvar nome" disabled={name.trim() === (user.displayName ?? '')}
        onSubmit={async () => { await api.updateMyName(name.trim() || null); onChanged(); return 'Nome salvo.'; }}>
        <TextField label="Nome" value={name} onChange={(e) => setName(e.target.value)} slotProps={{ htmlInput: { maxLength: 100 } }} />
      </Section>

      <Section title="E-mail" hint="O e-mail é o seu login. Depois da troca você entra de novo com o novo endereço. Confira a digitação: não há mensagem de confirmação."
        button="Trocar e-mail" disabled={!email.includes('@') || !emailPassword}
        onSubmit={async () => { await api.changeMyEmail(email.trim(), emailPassword); onSessionEnded(`E-mail trocado. Entre com ${email.trim()}.`); }}>
        <TextField type="email" label="Novo e-mail" value={email} onChange={(e) => setEmail(e.target.value)} />
        <TextField type="password" label="Senha atual para trocar o e-mail" value={emailPassword} autoComplete="current-password" onChange={(e) => setEmailPassword(e.target.value)} />
      </Section>

      <Section title="Senha" hint="Todas as suas sessões são encerradas e você entra com a nova senha." button="Trocar senha"
        disabled={!current || !isStrongPassword(next) || next !== repeat}
        onSubmit={async () => { await api.changeMyPassword(current, next); onSessionEnded('Senha trocada. Entre com a nova senha.'); }}>
        <TextField type="password" label="Senha atual" value={current} autoComplete="current-password" onChange={(e) => setCurrent(e.target.value)} />
        <TextField type="password" label="Nova senha" value={next} autoComplete="new-password" helperText={PASSWORD_RULE} onChange={(e) => setNext(e.target.value)} />
        <TextField type="password" label="Repita a nova senha" value={repeat} autoComplete="new-password" error={!!repeat && repeat !== next}
          helperText={repeat && repeat !== next ? 'As senhas não conferem' : undefined} onChange={(e) => setRepeat(e.target.value)} />
      </Section>

      {user.twoFactorEnabled ? (
        <Section title="Autenticação em dois fatores (MFA)" button="Trocar autenticador" disabled={!mfaPassword || !code.trim()}
          hint="Ativa. Para usar outro celular, confirme com a senha e um código do aplicativo atual ou de recuperação. Você entra de novo e cadastra o novo autenticador."
          onSubmit={async () => { await api.resetMyMfa(mfaPassword, code.trim()); onSessionEnded('MFA removido. Entre de novo e cadastre o novo autenticador.'); }}>
          <TextField type="password" label="Senha atual para trocar o MFA" value={mfaPassword} autoComplete="current-password" onChange={(e) => setMfaPassword(e.target.value)} />
          <TextField label="Código do autenticador ou de recuperação" value={code} autoComplete="one-time-code" onChange={(e) => setCode(e.target.value)} />
        </Section>
      ) : (
        <Paper sx={{ p: 2 }}>
          <Stack spacing={2}>
            <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>Autenticação em dois fatores (MFA)</Typography>
            <Typography variant="body2" color="text.secondary">Não cadastrada.</Typography>
            <Button variant="contained" onClick={onSetupMfa} sx={{ alignSelf: 'flex-start' }}>Ativar MFA</Button>
          </Stack>
        </Paper>
      )}
    </Stack>
  );
}
