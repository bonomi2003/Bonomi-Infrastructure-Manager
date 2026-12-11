import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import FormControlLabel from '@mui/material/FormControlLabel';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Switch from '@mui/material/Switch';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { AcronisAccount, AcronisSyncResult, AcronisWorkload, SaveAcronisAccount } from '../api/types';
import { accountErrors, ageLabel, ageTone, statusInfo } from '../lib/acronis';

export interface AcronisApi {
  listAcronisAccounts: () => Promise<AcronisAccount[]>;
  createAcronisAccount: (body: SaveAcronisAccount) => Promise<AcronisAccount>;
  updateAcronisAccount: (id: string, body: SaveAcronisAccount) => Promise<AcronisAccount>;
  deleteAcronisAccount: (id: string) => Promise<void>;
  testAcronisAccount: (id: string) => Promise<AcronisSyncResult>;
  syncAcronisAccount: (id: string) => Promise<AcronisSyncResult>;
  listAcronisWorkloads: () => Promise<AcronisWorkload[]>;
}

interface Props {
  api: AcronisApi;
  canManage: boolean;
}

const when = (iso: string | null) => (iso ? new Date(iso).toLocaleString('pt-BR') : '—');
const blank = { name: '', enabled: true, datacenterUrl: '', clientId: '', tenantId: '', clientSecret: '' };

/** Backup externo: estado das cópias em uma ou mais contas do Acronis Cyber Protect Cloud (SDD §28.4, §32). */
export function OffsiteBackupPage({ api, canManage }: Props) {
  const [accounts, setAccounts] = useState<AcronisAccount[] | null>(null);
  const [workloads, setWorkloads] = useState<AcronisWorkload[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [info, setInfo] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState<AcronisAccount | 'new' | null>(null);
  const [removing, setRemoving] = useState<AcronisAccount | null>(null);
  const [form, setForm] = useState(blank);

  const load = useCallback(async () => {
    try {
      const [a, w] = await Promise.all([api.listAcronisAccounts(), api.listAcronisWorkloads()]);
      setAccounts(a); setWorkloads(w);
    } catch (e) { setError((e as Error).message); }
  }, [api]);
  useEffect(() => { void load(); }, [load]);

  const openForm = (account: AcronisAccount | 'new') => {
    setForm(account === 'new' ? blank : {
      name: account.name, enabled: account.enabled, datacenterUrl: account.datacenterUrl, clientId: account.clientId,
      tenantId: account.tenantId ?? '', clientSecret: '',
    });
    setEditing(account);
  };
  const current = editing && editing !== 'new' ? editing : null;
  const otherNames = (accounts ?? []).filter((a) => a.id !== current?.id).map((a) => a.name);
  const errors = accountErrors(form, !!current?.secretConfigured, otherNames);

  const act = async (what: () => Promise<AcronisSyncResult>, ok: (r: AcronisSyncResult) => string) => {
    setBusy(true); setInfo(null); setError(null);
    try {
      const r = await what();
      if (r.ok) setInfo(ok(r)); else setError(r.error ?? 'Falha ao falar com o Acronis.');
      await load();
    } catch (e) { setError((e as Error).message); }
    finally { setBusy(false); }
  };

  const save = async () => {
    const body: SaveAcronisAccount = {
      name: form.name.trim(), enabled: form.enabled, datacenterUrl: form.datacenterUrl.trim(), clientId: form.clientId.trim(),
      tenantId: form.tenantId.trim() || null, clientSecret: form.clientSecret || null,
    };
    try {
      if (current) await api.updateAcronisAccount(current.id, body); else await api.createAcronisAccount(body);
      setEditing(null); await load();
    } catch (e) { setError((e as Error).message); }
  };

  const remove = async () => {
    if (!removing) return;
    try {
      await api.deleteAcronisAccount(removing.id);
      setInfo(`Conta ${removing.name} removida do BIM (nada foi alterado no Acronis).`);
      setRemoving(null); await load();
    } catch (e) { setError((e as Error).message); setRemoving(null); }
  };

  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement>) => setForm({ ...form, [k]: e.target.value });

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'center', mb: 2, gap: 1, flexWrap: 'wrap' }}>
        <Typography variant="h5" sx={{ fontWeight: 700, flexGrow: 1 }}>Backup externo (Acronis)</Typography>
        {canManage && <Button variant="contained" onClick={() => openForm('new')}>Adicionar conta</Button>}
      </Stack>
      {error && <Alert severity="error" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}
      {info && <Alert severity="success" sx={{ mb: 2 }} onClose={() => setInfo(null)}>{info}</Alert>}

      {accounts && accounts.length === 0 && (
        <Paper sx={{ p: 3, mb: 2 }}>
          <Typography variant="body1" sx={{ fontWeight: 600 }}>Nenhuma conta do Acronis configurada.</Typography>
          <Typography variant="body2" color="text.secondary">
            No console do Acronis Cyber Protect Cloud, crie um cliente de API (Configurações → Clientes de API) e adicione aqui a
            conta com a URL do datacenter, o client id e o client secret. Dá para cadastrar mais de uma conta. O BIM só lê o
            estado dos backups; não altera nada no Acronis.
          </Typography>
        </Paper>
      )}

      {(accounts ?? []).map((a) => (
        <Paper key={a.id} sx={{ p: 2, mb: 2 }} data-testid={`acronis-account-${a.id}`}>
          <Stack direction="row" sx={{ gap: 2, flexWrap: 'wrap', alignItems: 'center' }}>
            <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{a.name}</Typography>
            <Chip size="small" color={a.enabled ? (a.lastError ? 'warning' : 'success') : 'default'}
              label={a.enabled ? (a.lastError ? 'Com erro' : 'Ativo') : 'Desativado'} />
            <Typography variant="body2">{a.datacenterUrl}</Typography>
            <Typography variant="body2" color="text.secondary">Última sincronização: {when(a.lastSyncAt)} (a cada {a.syncMinutes} min)</Typography>
            <Typography variant="body2" color="text.secondary">{a.machines} máquina(s)</Typography>
            <Box sx={{ flexGrow: 1 }} />
            {canManage && (
              <Stack direction="row" sx={{ gap: 1, flexWrap: 'wrap' }}>
                <Button size="small" variant="outlined" disabled={busy}
                  onClick={() => void act(() => api.testAcronisAccount(a.id), (r) => `${a.name}: conexão ok, ${r.machines} máquina(s) no Acronis.`)}>Testar conexão</Button>
                <Button size="small" variant="outlined" disabled={busy}
                  onClick={() => void act(() => api.syncAcronisAccount(a.id), (r) => `${a.name}: ${r.machines} máquina(s), ${r.added} nova(s), ${r.removed} removida(s).`)}>Sincronizar agora</Button>
                <Button size="small" onClick={() => openForm(a)}>Editar</Button>
                <Button size="small" color="error" onClick={() => setRemoving(a)}>Remover</Button>
              </Stack>
            )}
          </Stack>
          {a.lastError && <Typography variant="body2" color="warning.main" sx={{ mt: 1 }}>Último erro: {a.lastError}</Typography>}
        </Paper>
      ))}

      {workloads.length > 0 && (
        <Paper sx={{ overflowX: 'auto' }}>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Máquina</TableCell><TableCell>Conta</TableCell><TableCell>Estado</TableCell><TableCell>Último backup ok</TableCell>
                <TableCell>Próximo</TableCell><TableCell>Planos</TableCell><TableCell>Servidor no BIM</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {workloads.map((w) => {
                const s = statusInfo(w.status);
                const hours = w.hasBackupPlan ? w.hoursSinceSuccess : null;
                return (
                  <TableRow key={w.id} sx={{ opacity: w.removed ? 0.5 : 1 }}>
                    <TableCell>{w.name}{w.removed && <Typography component="span" variant="caption" color="text.secondary"> (removida do Acronis)</Typography>}</TableCell>
                    <TableCell>{w.integrationName ?? '—'}</TableCell>
                    <TableCell><Chip size="small" color={s.color} label={s.label} /></TableCell>
                    <TableCell><Chip size="small" variant="outlined" color={ageTone(hours)} label={ageLabel(hours)} /></TableCell>
                    <TableCell>{when(w.nextBackupRun)}</TableCell>
                    <TableCell>{w.plans ?? '—'}</TableCell>
                    <TableCell>{w.serverName ?? <Typography component="span" variant="body2" color="text.secondary">não ligado</Typography>}</TableCell>
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </Paper>
      )}

      <Dialog open={editing !== null} onClose={() => setEditing(null)} fullWidth maxWidth="sm">
        <DialogTitle>{current ? `Conta ${current.name}` : 'Nova conta do Acronis'}</DialogTitle>
        <DialogContent>
          <Stack sx={{ gap: 2, mt: 1 }}>
            <TextField label="Nome da conta" placeholder="ex.: Bonomi, Cliente X" value={form.name} onChange={set('name')} />
            <TextField label="URL do datacenter" placeholder="https://br01-cloud.acronis.com" value={form.datacenterUrl} onChange={set('datacenterUrl')} />
            <TextField label="Client id" value={form.clientId} onChange={set('clientId')} />
            <TextField label="Client secret" type="password" value={form.clientSecret} onChange={set('clientSecret')}
              helperText={current?.secretConfigured ? 'Deixe em branco para manter o atual.' : 'Guardado cifrado; nunca é mostrado de volta.'} />
            <TextField label="Tenant do cliente (opcional)" value={form.tenantId} onChange={set('tenantId')}
              helperText="Só se o cliente de API foi criado no nível do parceiro." />
            <FormControlLabel control={<Switch checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} />} label="Monitoramento ativo" />
            {errors.map((e) => <Typography key={e} variant="body2" color="error">{e}</Typography>)}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setEditing(null)}>Cancelar</Button>
          <Button variant="contained" disabled={errors.length > 0} onClick={() => void save()}>Salvar</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={removing !== null} onClose={() => setRemoving(null)}>
        <DialogTitle>Remover a conta {removing?.name}?</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            O BIM para de monitorar essa conta e apaga as máquinas dela da lista. Nada é alterado no Acronis; dá para adicionar de novo depois.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setRemoving(null)}>Cancelar</Button>
          <Button color="error" variant="contained" onClick={() => void remove()}>Remover conta</Button>
        </DialogActions>
      </Dialog>
    </Box>
  );
}
