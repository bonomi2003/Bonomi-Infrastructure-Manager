import { useCallback, useEffect, useState, type FormEvent } from 'react';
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
import type { CreateUser, UserAccount } from '../api/types';
import { isStrongPassword, PASSWORD_RULE, roleLabel, roles as allRoles } from '../lib/users';

export interface UsersApi {
  listUsers: () => Promise<UserAccount[]>;
  createUser: (body: CreateUser) => Promise<UserAccount>;
  updateUser: (id: string, body: { displayName: string | null; roles: string[] }) => Promise<UserAccount>;
  setUserDisabled: (id: string, disabled: boolean) => Promise<void>;
  resetUserPassword: (id: string, newPassword: string) => Promise<void>;
  resetUserMfa: (id: string) => Promise<void>;
}

type DialogState =
  | { kind: 'create' }
  | { kind: 'edit' | 'password' | 'mfa' | 'disable' | 'enable'; user: UserAccount };

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));
const titles = {
  create: 'Novo usuário', edit: 'Editar usuário', password: 'Redefinir senha', mfa: 'Redefinir MFA', disable: 'Desativar usuário', enable: 'Reativar usuário',
};

function UserDialog({ state, api, onClose, onDone }: { state: DialogState; api: UsersApi; onClose: () => void; onDone: () => void }) {
  const user = state.kind === 'create' ? null : state.user;
  const [name, setName] = useState(user?.displayName ?? '');
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [roles, setRoles] = useState<string[]>(user?.roles ?? []);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const form = state.kind === 'create' || state.kind === 'edit';
  const needsPassword = state.kind === 'create' || state.kind === 'password';
  const valid = (!form || roles.length > 0) && (!needsPassword || isStrongPassword(password)) && (state.kind !== 'create' || email.includes('@'));
  const toggle = (r: string) => setRoles((x) => (x.includes(r) ? x.filter((v) => v !== r) : [...x, r]));

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setBusy(true);
    try {
      const displayName = name.trim() || null;
      switch (state.kind) {
        case 'create': await api.createUser({ email: email.trim(), password, roles, displayName }); break;
        case 'edit': await api.updateUser(state.user.id, { displayName, roles }); break;
        case 'password': await api.resetUserPassword(state.user.id, password); break;
        case 'mfa': await api.resetUserMfa(state.user.id); break;
        default: await api.setUserDisabled(state.user.id, state.kind === 'disable');
      }
      onDone();
    } catch (err) { setError(errorText(err)); setBusy(false); }
  };

  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <form onSubmit={(e) => void submit(e)}>
        <DialogTitle>{titles[state.kind]}{user && ` · ${user.email}`}</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {form && <TextField label="Nome" value={name} onChange={(e) => setName(e.target.value)} slotProps={{ htmlInput: { maxLength: 100 } }} />}
            {state.kind === 'create' && (
              <TextField type="email" label="E-mail" value={email} autoComplete="off" onChange={(e) => setEmail(e.target.value)} helperText="É o login da pessoa" />
            )}
            {needsPassword && (
              <TextField type="password" label={state.kind === 'create' ? 'Senha inicial' : 'Nova senha'} value={password} autoComplete="new-password"
                onChange={(e) => setPassword(e.target.value)} helperText={PASSWORD_RULE} />
            )}
            {form && (
              <Box>
                <FormLabel>Perfis</FormLabel>
                <FormGroup>
                  {allRoles.map((r) => (
                    <FormControlLabel key={r.value} control={<Checkbox size="small" checked={roles.includes(r.value)} onChange={() => toggle(r.value)} />}
                      label={<><Typography component="span" variant="body2">{r.label}</Typography>{' '}
                        <Typography component="span" variant="caption" color="text.secondary">{r.description}</Typography></>} />
                  ))}
                </FormGroup>
              </Box>
            )}
            {state.kind === 'edit' && <Typography variant="body2" color="text.secondary">Mudar os perfis encerra as sessões abertas da pessoa.</Typography>}
            {state.kind === 'password' && <Typography variant="body2" color="text.secondary">As sessões abertas da pessoa são encerradas. O MFA continua o mesmo.</Typography>}
            {state.kind === 'mfa' && <Typography variant="body2">Use quando a pessoa perdeu o celular. O autenticador atual deixa de valer e as sessões abertas são encerradas.</Typography>}
            {state.kind === 'disable' && <Typography variant="body2">A pessoa sai na hora e não consegue mais entrar. O histórico dela continua na auditoria.</Typography>}
            {state.kind === 'enable' && <Typography variant="body2">A pessoa volta a entrar com a mesma senha e os mesmos perfis.</Typography>}
            {error && <Alert severity="error">{error}</Alert>}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose}>Cancelar</Button>
          <Button type="submit" variant="contained" disabled={busy || !valid}>{form || needsPassword ? 'Salvar' : 'Confirmar'}</Button>
        </DialogActions>
      </form>
    </Dialog>
  );
}

/** Usuários (SDD §40, D81). */
export function UsersPage({ api, currentUserId, onOpenProfile }: { api: UsersApi; currentUserId: string; onOpenProfile: () => void }) {
  const [users, setUsers] = useState<UserAccount[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [dialog, setDialog] = useState<DialogState | null>(null);
  const load = useCallback(async () => {
    try { setUsers(await api.listUsers()); setError(null); } catch (e) { setError(errorText(e)); }
  }, [api]);
  useEffect(() => { void load(); }, [load]);

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'center', mb: 2, gap: 1 }}>
        <Typography variant="h5" sx={{ fontWeight: 700, flexGrow: 1 }}>Usuários</Typography>
        <Button variant="contained" onClick={() => setDialog({ kind: 'create' })}>Novo usuário</Button>
      </Stack>
      {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
      {users && (
        <Paper sx={{ overflowX: 'auto' }}>
          <Table size="small" aria-label="usuários">
            <TableHead><TableRow><TableCell>Usuário</TableCell><TableCell>Perfis</TableCell><TableCell>MFA</TableCell><TableCell>Situação</TableCell><TableCell /></TableRow></TableHead>
            <TableBody>
              {users.map((u) => (
                <TableRow key={u.id}>
                  <TableCell>
                    {u.displayName && <Typography variant="body2" sx={{ fontWeight: 600 }}>{u.displayName}</Typography>}
                    <Typography variant="body2" color={u.displayName ? 'text.secondary' : undefined}>{u.email}</Typography>
                  </TableCell>
                  <TableCell><Stack direction="row" sx={{ gap: 0.5, flexWrap: 'wrap' }}>{u.roles.map((r) => <Chip key={r} size="small" label={roleLabel(r)} />)}</Stack></TableCell>
                  <TableCell>{u.twoFactorEnabled ? 'Ativo' : 'Não cadastrado'}</TableCell>
                  <TableCell><Chip size="small" color={u.disabled ? 'default' : 'success'} label={u.disabled ? 'Desativado' : 'Ativo'} /></TableCell>
                  <TableCell align="right">
                    {u.id === currentUserId ? <Button size="small" onClick={onOpenProfile}>Meus dados</Button> : (
                      <Stack direction="row" sx={{ justifyContent: 'flex-end', flexWrap: 'wrap' }}>
                        <Button size="small" onClick={() => setDialog({ kind: 'edit', user: u })}>Editar</Button>
                        <Button size="small" onClick={() => setDialog({ kind: 'password', user: u })}>Redefinir senha</Button>
                        {u.twoFactorEnabled && <Button size="small" onClick={() => setDialog({ kind: 'mfa', user: u })}>Redefinir MFA</Button>}
                        <Button size="small" color={u.disabled ? 'primary' : 'error'} onClick={() => setDialog({ kind: u.disabled ? 'enable' : 'disable', user: u })}>
                          {u.disabled ? 'Reativar' : 'Desativar'}
                        </Button>
                      </Stack>
                    )}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </Paper>
      )}
      {dialog && <UserDialog state={dialog} api={api} onClose={() => setDialog(null)} onDone={() => { setDialog(null); void load(); }} />}
    </Box>
  );
}
