import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogContentText from '@mui/material/DialogContentText';
import DialogTitle from '@mui/material/DialogTitle';
import IconButton from '@mui/material/IconButton';
import LinearProgress from '@mui/material/LinearProgress';
import MenuItem from '@mui/material/MenuItem';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import Checkbox from '@mui/material/Checkbox';
import FormControlLabel from '@mui/material/FormControlLabel';
import Tab from '@mui/material/Tab';
import TableRow from '@mui/material/TableRow';
import Tabs from '@mui/material/Tabs';
import TextField from '@mui/material/TextField';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import AddIcon from '@mui/icons-material/Add';
import InfoIcon from '@mui/icons-material/InfoOutlined';
import type { CreateServer, EnvironmentInfo, MetricSample, RegisterServerResult, ServerDetail } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatPercent, serverStatusLabel, serverStatusTone } from '../lib/format';
import { formatDateTime } from '../lib/databases';
import { installCommands } from '../lib/agentInstall';

type InstallTab = 'windows' | 'linux' | 'env';
import { formatBytes } from '../lib/docker';
import { environmentLabel } from '../lib/environments';

export interface ServersApi {
  listServerDetails: (environmentId?: string | null) => Promise<ServerDetail[]>;
  registerServer: (body: CreateServer) => Promise<RegisterServerResult>;
  getServerMetrics: (id: string) => Promise<MetricSample[]>;
  setMaintenance: (id: string, enabled: boolean) => Promise<void>;
  revokeAgent: (agentId: string, reason: string) => Promise<void>;
  updateServer: (id: string, body: CreateServer) => Promise<unknown>;
  removeServer: (id: string, reason: string) => Promise<void>;
}

interface Props {
  api: ServersApi;
  environments: EnvironmentInfo[];
  environmentId: string | null;
  canWrite: boolean;
  canRevoke: boolean;
  realtime?: RealtimeSource;
}

const emptyForm = (environmentId: string): CreateServer => ({
  name: '', hostname: null, privateIp: '', publicIp: null, environmentId, provider: null, datacenter: null, purpose: null,
});

const toneColor = (tone: string) => (tone === 'success' ? 'success' : tone === 'error' ? 'error' : tone === 'warning' ? 'warning' : 'info');

/** Servidores do ambiente: cadastro com token do agente, detalhe, manutenção e revogação (SDD §21). */
export function ServersPage({ api, environments, environmentId, canWrite, canRevoke, realtime }: Props) {
  const [servers, setServers] = useState<ServerDetail[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [form, setForm] = useState<CreateServer | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const [editingId, setEditingId] = useState<string | null>(null);
  const [removing, setRemoving] = useState(false);
  const [removeReason, setRemoveReason] = useState('');
  const [removeError, setRemoveError] = useState<string | null>(null);
  const [registered, setRegistered] = useState<RegisterServerResult | null>(null);
  const [installTab, setInstallTab] = useState<InstallTab>('windows');
  const [detail, setDetail] = useState<ServerDetail | null>(null);
  const [metrics, setMetrics] = useState<MetricSample[] | null>(null);
  const [revoking, setRevoking] = useState(false);
  const [reason, setReason] = useState('');
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      const list = await api.listServerDetails(environmentId);
      setServers(list);
      setDetail((d) => (d ? list.find((s) => s.id === d.id) ?? d : d));
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [api, environmentId]);

  useEffect(() => { void refresh(); }, [refresh]);
  useEffect(() => {
    if (!realtime) return;
    const off = realtime.subscribe('serverChanged', () => void refresh());
    return () => off();
  }, [realtime, refresh]);

  const openDetail = async (s: ServerDetail) => {
    setDetail(s);
    setMetrics(null);
    try { setMetrics(await api.getServerMetrics(s.id)); } catch { setMetrics([]); }
  };

  const set = <K extends keyof CreateServer>(key: K, value: string) =>
    setForm((f) => (f ? { ...f, [key]: (key === 'name' || key === 'privateIp' || key === 'environmentId') ? value : value.trim() === '' ? null : value } : f));

  const closeForm = () => { setForm(null); setEditingId(null); setFormError(null); };

  const startEdit = (s: ServerDetail) => {
    setEditingId(s.id);
    setForm({
      name: s.name, hostname: s.hostname, privateIp: s.privateIp, publicIp: s.publicIp, environmentId: s.environmentId,
      provider: s.provider, datacenter: s.datacenter, purpose: s.purpose,
    });
    closeDetail();
  };

  const closeDetail = () => { setDetail(null); setRevoking(false); setRemoving(false); setRemoveReason(''); setRemoveError(null); };

  const remove = async () => {
    if (!detail) return;
    setRemoveError(null);
    try {
      await api.removeServer(detail.id, removeReason.trim());
      setNotice({ text: `${detail.name} removido. O agente dele foi revogado.`, severity: 'success' });
      closeDetail();
      await refresh();
    } catch (e) {
      setRemoveError(e instanceof Error ? e.message : String(e));
    }
  };

  const register = async () => {
    if (!form) return;
    setFormError(null);
    if (editingId) {
      try {
        await api.updateServer(editingId, form);
        setNotice({ text: `${form.name} atualizado.`, severity: 'success' });
        closeForm();
        await refresh();
      } catch (e) {
        setFormError(e instanceof Error ? e.message : String(e));
      }
      return;
    }
    try {
      const result = await api.registerServer(form);
      setForm(null);
      setRegistered(result);
      await refresh();
    } catch (e) {
      setFormError(e instanceof Error ? e.message : String(e));
    }
  };

  const toggleMaintenance = async (s: ServerDetail) => {
    const enable = s.status !== 'Maintenance';
    try {
      await api.setMaintenance(s.id, enable);
      setNotice({ text: enable ? `${s.name} em manutenção: alertas suspensos.` : `${s.name} saiu da manutenção.`, severity: 'success' });
      await refresh();
    } catch (e) {
      setNotice({ text: `Não foi possível alterar a manutenção: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  const revoke = async () => {
    if (!detail?.agentId) return;
    try {
      await api.revokeAgent(detail.agentId, reason.trim());
      setNotice({ text: `Agente de ${detail.name} revogado. Ele não conecta mais ao BIM.`, severity: 'success' });
      setRevoking(false);
      setReason('');
      await refresh();
    } catch (e) {
      setNotice({ text: `Não foi possível revogar: ${e instanceof Error ? e.message : e}`, severity: 'error' });
    }
  };

  const [withSql, setWithSql] = useState(false);
  const envName = (id: string) => environmentLabel(environments.find((e) => e.id === id));
  const commands = registered
    ? installCommands({
        bimUrl: globalThis.location?.origin || 'https://BIM-01',
        grpcUrl: registered.agentGatewayUrl,
        serverId: registered.server.id,
        token: registered.enrollmentToken,
        sqlServer: withSql,
      })
    : null;
  const shownCommand = commands ? commands[installTab] : '';

  return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="h5" sx={{ fontWeight: 700 }}>Servidores</Typography>
          <Typography variant="body1" color="text.secondary">Máquinas do ambiente e os agentes que as monitoram</Typography>
        </Box>
        {canWrite && (
          <Button variant="contained" startIcon={<AddIcon />} onClick={() => setForm(emptyForm(environmentId ?? environments[0]?.id ?? ''))}>
            Novo servidor
          </Button>
        )}
      </Box>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os servidores ({error}).</Alert>}
      {servers === null && !error && <LinearProgress />}

      <TableContainer component={Paper}>
        <Table size="small" aria-label="servidores">
          <TableHead>
            <TableRow>
              <TableCell>Servidor</TableCell>
              <TableCell>IP privado</TableCell>
              <TableCell>Situação</TableCell>
              <TableCell>Agente</TableCell>
              <TableCell>Último contato</TableCell>
              <TableCell align="right">CPU</TableCell>
              <TableCell align="right">Memória</TableCell>
              <TableCell align="right">Disco</TableCell>
              <TableCell align="right">Ações</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {servers?.length === 0 && (
              <TableRow><TableCell colSpan={9}><Typography variant="body2" color="text.secondary">Nenhum servidor neste ambiente.</Typography></TableCell></TableRow>
            )}
            {servers?.map((s) => (
              <TableRow key={s.id} hover>
                <TableCell>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>{s.name}</Typography>
                  <Typography variant="caption" color="text.secondary">{s.purpose ?? s.hostname}</Typography>
                </TableCell>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{s.privateIp}</TableCell>
                <TableCell><Chip size="small" variant="outlined" label={serverStatusLabel(s.status)} color={toneColor(serverStatusTone(s.status))} /></TableCell>
                <TableCell>
                  {s.agentRevoked ? <Chip size="small" color="error" variant="outlined" label="Revogado" />
                    : s.agentId ? <Typography variant="body2">{s.agentVersion ?? '—'}</Typography>
                      : <Typography variant="body2" color="text.secondary">Aguardando registro</Typography>}
                </TableCell>
                <TableCell>{formatDateTime(s.lastHeartbeatAt)}</TableCell>
                <TableCell align="right">{formatPercent(s.metrics?.cpuPercent)}</TableCell>
                <TableCell align="right">{formatPercent(s.metrics?.memoryPercent)}</TableCell>
                <TableCell align="right">{formatPercent(s.metrics?.diskPercent)}</TableCell>
                <TableCell align="right">
                  <Tooltip title="Detalhes">
                    <IconButton size="small" aria-label={`Detalhes de ${s.name}`} onClick={() => void openDetail(s)}><InfoIcon fontSize="small" /></IconButton>
                  </Tooltip>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>

      <Dialog open={form !== null} onClose={closeForm} maxWidth="sm" fullWidth>
        <DialogTitle>{editingId ? `Editar ${form?.name ?? ''}` : 'Novo servidor'}</DialogTitle>
        <DialogContent>
          {formError && <Alert severity="error" sx={{ mb: 2 }}>{formError}</Alert>}
          {form && (
            <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, gap: 2, mt: 1 }}>
              <TextField label="Nome" required size="small" value={form.name} onChange={(e) => set('name', e.target.value)} />
              <TextField label="Hostname" size="small" value={form.hostname ?? ''} onChange={(e) => set('hostname', e.target.value)} />
              <TextField label="IP privado" required size="small" value={form.privateIp} onChange={(e) => set('privateIp', e.target.value)}
                helperText="Endereço na rede privada/WireGuard" />
              <TextField label="IP público" size="small" value={form.publicIp ?? ''} onChange={(e) => set('publicIp', e.target.value)} />
              <TextField select label="Ambiente" size="small" value={form.environmentId} onChange={(e) => set('environmentId', e.target.value)}>
                {environments.map((e) => <MenuItem key={e.id} value={e.id}>{environmentLabel(e)}</MenuItem>)}
              </TextField>
              <TextField label="Finalidade" size="small" value={form.purpose ?? ''} onChange={(e) => set('purpose', e.target.value)}
                placeholder="SQL primário, aplicação…" />
              <TextField label="Provedor" size="small" value={form.provider ?? ''} onChange={(e) => set('provider', e.target.value)} />
              <TextField label="Datacenter" size="small" value={form.datacenter ?? ''} onChange={(e) => set('datacenter', e.target.value)} />
            </Box>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={closeForm}>Cancelar</Button>
          <Button variant="contained" disabled={!form?.name.trim() || !form?.privateIp.trim() || !form?.environmentId} onClick={() => void register()}>
            {editingId ? 'Salvar' : 'Cadastrar'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={registered !== null} onClose={() => setRegistered(null)} maxWidth="md" fullWidth>
        <DialogTitle>{registered ? `${registered.server.name} cadastrado` : ''}</DialogTitle>
        <DialogContent>
          <Alert severity="warning" sx={{ mb: 2 }}>
            {`O token de registro aparece só agora e vale até ${formatDateTime(registered?.enrollmentTokenExpiresAt ?? null)}. Copie antes de fechar.`}
          </Alert>
          <Tabs value={installTab} onChange={(_, v: InstallTab) => setInstallTab(v)} sx={{ mb: 1 }}>
            <Tab value="windows" label="Windows Server" />
            <Tab value="linux" label="Linux" />
            <Tab value="env" label="Manual" />
          </Tabs>
          <DialogContentText sx={{ mb: 1 }}>
            {installTab === 'windows' && 'No servidor, abra o PowerShell como Administrador e cole o comando. Ele baixa o agente do BIM, confere o SHA-256 e cria o serviço "Bonomi Infrastructure Agent".'}
            {installTab === 'linux' && 'No servidor, cole o comando num terminal com sudo. Ele baixa o agente do BIM, confere o SHA-256 e cria o serviço bonomi-agent (systemd).'}
            {installTab === 'env' && 'Para instalar à mão (container ou outro gerenciador de serviços), use estas variáveis de ambiente.'}
            {' '}O endereço do canal dos agentes deve ser o IP do BIM na rede privada (WireGuard).
          </DialogContentText>
          {installTab === 'windows' && (
            <FormControlLabel sx={{ mb: 1 }} label="Servidor com SQL Server"
              control={<Checkbox size="small" checked={withSql} onChange={(e) => setWithSql(e.target.checked)} />} />
          )}
          <Box component="pre" data-testid="install-command" sx={{ p: 2, bgcolor: 'action.hover', borderRadius: 1, fontSize: 13, whiteSpace: 'pre-wrap', wordBreak: 'break-all' }}>{shownCommand}</Box>
          {installTab !== 'env' && (
            <Typography variant="body2" color="text.secondary">
              {installTab === 'windows'
                ? 'Com SQL Server, o mesmo comando cria C:\\BIM\\Backups e C:\\BIM\\Inbox, libera o envio direto só para o túnel e dá ao agente o acesso ao SQL (sem senha e sem sysadmin). Depois escolha na tela Bancos quais bancos o BIM protege.'
                : 'Servidor SQL: rode de novo acrescentando a conexão e as pastas (ex.: --sql-connection, --backup-dir, --shipping-root, --database). O que já estava configurado é mantido.'}
            </Typography>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => void navigator.clipboard?.writeText(shownCommand)}>Copiar</Button>
          <Button variant="contained" onClick={() => setRegistered(null)}>Fechar</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={detail !== null} onClose={closeDetail} maxWidth="md" fullWidth>
        <DialogTitle>{detail?.name}</DialogTitle>
        <DialogContent>
          {detail && (
            <>
              <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr 1fr' }, gap: 2, mb: 3 }}>
                {[
                  ['Situação', serverStatusLabel(detail.status)], ['Ambiente', envName(detail.environmentId)], ['Hostname', detail.hostname],
                  ['IP privado', detail.privateIp], ['IP público', detail.publicIp ?? '—'], ['Sistema', detail.operatingSystem ?? '—'],
                  ['CPUs', detail.cpuCount?.toString() ?? '—'], ['Memória', detail.memoryBytes ? formatBytes(detail.memoryBytes) : '—'],
                  ['Disco', detail.storageBytes ? formatBytes(detail.storageBytes) : '—'], ['Provedor', [detail.provider, detail.datacenter].filter(Boolean).join(' · ') || '—'],
                  ['Agente', detail.agentRevoked ? 'Revogado' : detail.agentVersion ?? 'Aguardando registro'], ['Último contato', formatDateTime(detail.lastHeartbeatAt)],
                ].map(([label, value]) => (
                  <Box key={label}>
                    <Typography variant="caption" color="text.secondary">{label}</Typography>
                    <Typography variant="body2">{value}</Typography>
                  </Box>
                ))}
              </Box>

              <Typography variant="subtitle2" sx={{ mb: 1 }}>Métricas recentes</Typography>
              {metrics === null && <LinearProgress />}
              {metrics?.length === 0 && <Typography variant="body2" color="text.secondary">Sem métricas ainda.</Typography>}
              {!!metrics?.length && (
                <Table size="small" aria-label="métricas">
                  <TableHead>
                    <TableRow><TableCell>Coletado</TableCell><TableCell align="right">CPU</TableCell><TableCell align="right">Memória</TableCell><TableCell align="right">Disco</TableCell></TableRow>
                  </TableHead>
                  <TableBody>
                    {metrics.slice(0, 10).map((m) => (
                      <TableRow key={m.collectedAt}>
                        <TableCell>{formatDateTime(m.collectedAt)}</TableCell>
                        <TableCell align="right">{formatPercent(m.cpuPercent)}</TableCell>
                        <TableCell align="right">{formatPercent(m.memoryPercent)}</TableCell>
                        <TableCell align="right">{formatPercent(m.diskPercent)}</TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}

              {revoking && (
                <Box sx={{ mt: 3 }}>
                  <Alert severity="error" sx={{ mb: 2 }}>
                    O certificado do agente deixa de valer na hora. Para voltar, é preciso cadastrar o servidor de novo.
                  </Alert>
                  <TextField label="Motivo" fullWidth size="small" value={reason} onChange={(e) => setReason(e.target.value)} />
                </Box>
              )}

              {removing && (
                <Box sx={{ mt: 3 }}>
                  <Alert severity="error" sx={{ mb: 2 }}>
                    O servidor sai das listas e o agente dele é revogado. O histórico e a auditoria ficam guardados.
                    Servidores que fazem parte de um grupo de sincronização não podem ser removidos.
                  </Alert>
                  {removeError && <Alert severity="warning" sx={{ mb: 2 }}>{removeError}</Alert>}
                  <TextField label="Motivo da remoção" fullWidth size="small" value={removeReason} onChange={(e) => setRemoveReason(e.target.value)} />
                </Box>
              )}
            </>
          )}
        </DialogContent>
        <DialogActions>
          {detail && canWrite && !removing && !revoking && (
            <Button onClick={() => startEdit(detail)}>Editar</Button>
          )}
          {detail && canWrite && !removing && !revoking && (
            <Button color="error" onClick={() => setRemoving(true)}>Remover servidor</Button>
          )}
          {removing && (
            <Button color="error" variant="contained" disabled={removeReason.trim().length < 3} onClick={() => void remove()}>Confirmar remoção</Button>
          )}
          {detail && canWrite && (
            <Button onClick={() => void toggleMaintenance(detail)}>
              {detail.status === 'Maintenance' ? 'Sair da manutenção' : 'Entrar em manutenção'}
            </Button>
          )}
          {detail?.agentId && !detail.agentRevoked && canRevoke && !revoking && (
            <Button color="error" onClick={() => setRevoking(true)}>Revogar agente</Button>
          )}
          {revoking && (
            <Button color="error" variant="contained" disabled={reason.trim().length < 3} onClick={() => void revoke()}>Confirmar revogação</Button>
          )}
          <Button onClick={closeDetail}>Fechar</Button>
        </DialogActions>
      </Dialog>

      <Snackbar open={notice !== null} autoHideDuration={6000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)} sx={{ width: '100%' }}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
