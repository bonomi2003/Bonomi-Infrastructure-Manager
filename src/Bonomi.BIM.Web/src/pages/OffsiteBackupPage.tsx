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
import type { AcronisIntegration, AcronisSyncResult, AcronisWorkload, SaveAcronisIntegration } from '../api/types';
import { ageLabel, ageTone, integrationErrors, statusInfo } from '../lib/acronis';

export interface AcronisApi {
  getAcronis: () => Promise<AcronisIntegration>;
  saveAcronis: (body: SaveAcronisIntegration) => Promise<AcronisIntegration>;
  testAcronis: () => Promise<AcronisSyncResult>;
  syncAcronis: () => Promise<AcronisSyncResult>;
  listAcronisWorkloads: () => Promise<AcronisWorkload[]>;
}

interface Props {
  api: AcronisApi;
  canManage: boolean;
}

const when = (iso: string | null) => (iso ? new Date(iso).toLocaleString('pt-BR') : '—');

/** Backup externo: estado das cópias no Acronis Cyber Protect Cloud (SDD §28.4). */
export function OffsiteBackupPage({ api, canManage }: Props) {
  const [integration, setIntegration] = useState<AcronisIntegration | null>(null);
  const [workloads, setWorkloads] = useState<AcronisWorkload[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [info, setInfo] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [open, setOpen] = useState(false);
  const [form, setForm] = useState({ enabled: true, datacenterUrl: '', clientId: '', tenantId: '', clientSecret: '' });

  const load = useCallback(async () => {
    try {
      const [i, w] = await Promise.all([api.getAcronis(), api.listAcronisWorkloads()]);
      setIntegration(i); setWorkloads(w);
    } catch (e) { setError((e as Error).message); }
  }, [api]);
  useEffect(() => { void load(); }, [load]);

  const openForm = () => {
    setForm({
      enabled: integration?.configured ? integration.enabled : true, datacenterUrl: integration?.datacenterUrl ?? '',
      clientId: integration?.clientId ?? '', tenantId: integration?.tenantId ?? '', clientSecret: '',
    });
    setOpen(true);
  };
  const errors = integrationErrors(form, !!integration?.secretConfigured);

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
    try {
      await api.saveAcronis({
        enabled: form.enabled, datacenterUrl: form.datacenterUrl.trim(), clientId: form.clientId.trim(),
        tenantId: form.tenantId.trim() || null, clientSecret: form.clientSecret || null,
      });
      setOpen(false); await load();
    } catch (e) { setError((e as Error).message); }
  };

  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement>) => setForm({ ...form, [k]: e.target.value });

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'center', mb: 2, gap: 1, flexWrap: 'wrap' }}>
        <Typography variant="h5" sx={{ fontWeight: 700, flexGrow: 1 }}>Backup externo (Acronis)</Typography>
        {canManage && integration?.configured && (
          <>
            <Button variant="outlined" disabled={busy} onClick={() => void act(api.testAcronis, (r) => `Conexão ok: ${r.machines} máquina(s) no Acronis.`)}>Testar conexão</Button>
            <Button variant="outlined" disabled={busy} onClick={() => void act(api.syncAcronis, (r) => `Sincronizado: ${r.machines} máquina(s), ${r.added} nova(s), ${r.removed} removida(s).`)}>Sincronizar agora</Button>
          </>
        )}
        {canManage && <Button variant="contained" onClick={openForm}>Configurar</Button>}
      </Stack>
      {error && <Alert severity="error" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}
      {info && <Alert severity="success" sx={{ mb: 2 }} onClose={() => setInfo(null)}>{info}</Alert>}

      {integration && !integration.configured && (
        <Paper sx={{ p: 3, mb: 2 }}>
          <Typography variant="body1" sx={{ fontWeight: 600 }}>Acronis ainda não configurado.</Typography>
          <Typography variant="body2" color="text.secondary">
            No console do Acronis Cyber Protect Cloud, crie um cliente de API (Configurações → Clientes de API) e informe aqui a
            URL do datacenter, o client id e o client secret. O BIM só lê o estado dos backups; não altera nada no Acronis.
          </Typography>
        </Paper>
      )}

      {integration?.configured && (
        <Paper sx={{ p: 2, mb: 2 }}>
          <Stack direction="row" sx={{ gap: 2, flexWrap: 'wrap', alignItems: 'center' }}>
            <Chip size="small" color={integration.enabled ? (integration.lastError ? 'warning' : 'success') : 'default'}
              label={integration.enabled ? (integration.lastError ? 'Com erro' : 'Ativo') : 'Desativado'} />
            <Typography variant="body2">{integration.datacenterUrl}</Typography>
            <Typography variant="body2" color="text.secondary">Última sincronização: {when(integration.lastSyncAt)} (a cada {integration.syncMinutes} min)</Typography>
            <Typography variant="body2" color="text.secondary">{integration.machines} máquina(s)</Typography>
          </Stack>
          {integration.lastError && <Typography variant="body2" color="warning.main" sx={{ mt: 1 }}>Último erro: {integration.lastError}</Typography>}
        </Paper>
      )}

      {workloads.length > 0 && (
        <Paper sx={{ overflowX: 'auto' }}>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Máquina</TableCell><TableCell>Estado</TableCell><TableCell>Último backup ok</TableCell>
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

      <Dialog open={open} onClose={() => setOpen(false)} fullWidth maxWidth="sm">
        <DialogTitle>Acronis Cyber Protect Cloud</DialogTitle>
        <DialogContent>
          <Stack sx={{ gap: 2, mt: 1 }}>
            <TextField label="URL do datacenter" placeholder="https://br01-cloud.acronis.com" value={form.datacenterUrl} onChange={set('datacenterUrl')} />
            <TextField label="Client id" value={form.clientId} onChange={set('clientId')} />
            <TextField label="Client secret" type="password" value={form.clientSecret} onChange={set('clientSecret')}
              helperText={integration?.secretConfigured ? 'Deixe em branco para manter o atual.' : 'Guardado cifrado; nunca é mostrado de volta.'} />
            <TextField label="Tenant do cliente (opcional)" value={form.tenantId} onChange={set('tenantId')}
              helperText="Só se o cliente de API foi criado no nível do parceiro." />
            <FormControlLabel control={<Switch checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} />} label="Monitoramento ativo" />
            {errors.map((e) => <Typography key={e} variant="body2" color="error">{e}</Typography>)}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setOpen(false)}>Cancelar</Button>
          <Button variant="contained" disabled={errors.length > 0} onClick={() => void save()}>Salvar</Button>
        </DialogActions>
      </Dialog>
    </Box>
  );
}
