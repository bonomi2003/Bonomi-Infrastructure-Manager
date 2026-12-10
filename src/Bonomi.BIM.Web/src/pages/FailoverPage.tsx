import { useCallback, useEffect, useState } from 'react';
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
import Snackbar from '@mui/material/Snackbar';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { CreateFailover, Failover, FailoverSettings, FailoverValidation, Quorum, ServerSummary, SyncGroup, SyncMember } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatDateTime } from '../lib/databases';
import { formatLag } from '../lib/sync';
import {
  canApprove, canExecute, failoverKindLabel, failoverStatusLabel, failoverStatusTone, fencingMethodLabel, fencingMethods, stepLabel, stepStatusLabel,
} from '../lib/failover';

export interface FailoverApi {
  loadGroups: () => Promise<SyncGroup[]>;
  loadServers: () => Promise<ServerSummary[]>;
  getQuorum: (groupId: string) => Promise<Quorum>;
  listFailovers: (groupId?: string) => Promise<Failover[]>;
  validateFailover: (groupId: string, targetServerId: string, planned: boolean) => Promise<FailoverValidation>;
  requestFailover: (body: CreateFailover) => Promise<Failover>;
  requestRebuild: (groupId: string, serverId: string, shippingPath: string) => Promise<Failover>;
  failoverAction: (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel') => Promise<Failover>;
  saveFailoverSettings: (groupId: string, body: FailoverSettings) => Promise<unknown>;
}

interface Props {
  api: FailoverApi;
  userEmail: string;
  canRequest: boolean;
  canApprove: boolean;
  canManage: boolean;
  realtime?: RealtimeSource;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));

const roleLabels: Record<string, string> = { Primary: 'Primário', Secondary: 'Secundário', Fenced: 'Isolado', Rebuilding: 'Reconstruindo' };
const roleColor = (role: string) => (role === 'Primary' ? 'success' : role === 'Fenced' ? 'error' : role === 'Rebuilding' ? 'warning' : 'info');
const voterKinds: Record<string, string> = { Bim: 'BIM', Secondary: 'Secundário', Witness: 'Testemunha' };
const voteLabel = (v: boolean | null) => (v === null ? 'Sem voto' : v ? 'Primário indisponível' : 'Alcança o primário');

function QuorumCard({ quorum }: { quorum: Quorum | null }) {
  if (!quorum) return null;
  return (
    <Paper sx={{ p: 2 }} data-testid="quorum">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>Quórum</Typography>
        <Chip size="small" color={!quorum.configured ? 'warning' : quorum.reached ? 'error' : 'success'}
          label={!quorum.configured ? 'Não configurado (mínimo 3 votantes)' : quorum.reached ? 'Quórum atingido: primário indisponível' : 'Quórum não atingido'} />
      </Stack>
      <Typography variant="body2" color="text.secondary">
        {quorum.votes} de {quorum.voters.length} votos pelo failover (mínimo {quorum.required}). Votos valem por 60 s.
      </Typography>
      <Table size="small" aria-label="votantes">
        <TableHead><TableRow><TableCell>Votante</TableCell><TableCell>Tipo</TableCell><TableCell>Voto</TableCell><TableCell>Falhas seguidas</TableCell><TableCell>Quando</TableCell></TableRow></TableHead>
        <TableBody>
          {quorum.voters.map((v) => (
            <TableRow key={v.voterId}>
              <TableCell>{v.name}</TableCell>
              <TableCell>{voterKinds[v.kind] ?? v.kind}</TableCell>
              <TableCell>{voteLabel(v.primaryUnavailable)}</TableCell>
              <TableCell>{v.consecutiveFailures}</TableCell>
              <TableCell>{v.observedAt ? formatDateTime(v.observedAt) : '—'}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </Paper>
  );
}

function OperationCard({ op, userEmail, canRequest, canApproveOps, onAction }: {
  op: Failover; userEmail: string; canRequest: boolean; canApproveOps: boolean; onAction: (id: string, a: 'approve' | 'execute' | 'resume' | 'cancel') => void;
}) {
  return (
    <Paper sx={{ p: 2 }} data-testid={`failover-${op.id}`}>
      <Stack direction={{ xs: 'column', md: 'row' }} spacing={1} sx={{ alignItems: { md: 'center' }, mb: 1 }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{failoverKindLabel(op.kind)} para {op.targetServerName}</Typography>
        <Chip size="small" color={failoverStatusTone(op.status)} label={failoverStatusLabel(op.status)} />
        <Box sx={{ flexGrow: 1 }} />
        {canApprove(op, userEmail, canApproveOps) && <Button size="small" variant="contained" onClick={() => onAction(op.id, 'approve')}>Aprovar</Button>}
        {canRequest && canExecute(op) && <Button size="small" variant="contained" color="warning" onClick={() => onAction(op.id, 'execute')}>Executar</Button>}
        {canRequest && op.status === 'Blocked' && <Button size="small" variant="contained" onClick={() => onAction(op.id, 'resume')}>Retomar</Button>}
        {canRequest && (op.status === 'AwaitingApproval' || op.status === 'Blocked') && (
          <Button size="small" color="inherit" onClick={() => onAction(op.id, 'cancel')}>Cancelar</Button>
        )}
      </Stack>
      <Typography variant="body2" color="text.secondary">
        Pedido por {op.requestedBy} em {formatDateTime(op.requestedAt)} · geração {op.baseGeneration}
        {op.approvedBy && ` · aprovado por ${op.approvedBy}`}
        {op.approvalExpiresAt && op.status === 'AwaitingApproval' && ` (válido até ${formatDateTime(op.approvalExpiresAt)})`}
      </Typography>
      {op.fencingMethod && (
        <Typography variant="body2" color="text.secondary">
          Isolamento: {fencingMethodLabel(op.fencingMethod)}{op.fencingEvidence && ` · ${op.fencingEvidence}`}
        </Typography>
      )}
      {(op.observedRpoSeconds != null || op.observedRtoSeconds != null) && (
        <Typography variant="body2">RPO observado: {formatLag(op.observedRpoSeconds)} · RTO observado: {formatLag(op.observedRtoSeconds)}</Typography>
      )}
      <Table size="small" aria-label={`passos de ${op.id}`} sx={{ mt: 1 }}>
        <TableBody>
          {op.steps.map((s) => (
            <TableRow key={s.type}>
              <TableCell>{stepLabel(s.type)}</TableCell>
              <TableCell>
                <Chip size="small" variant="outlined" label={stepStatusLabel(s.status)}
                  color={s.status === 'Completed' ? 'success' : s.status === 'Failed' ? 'error' : 'default'} />
              </TableCell>
              <TableCell>{s.attempts > 0 ? `${s.attempts} tentativa(s)` : ''}</TableCell>
              <TableCell sx={{ color: s.error ? 'error.main' : undefined }}>{s.error ?? s.detail ?? ''}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </Paper>
  );
}

function RequestDialog({ open, group, onClose, api, onDone }: {
  open: boolean; group: SyncGroup; onClose: () => void; api: FailoverApi; onDone: () => void;
}) {
  const [planned, setPlanned] = useState(false);
  const [target, setTarget] = useState('');
  const [method, setMethod] = useState('');
  const [evidence, setEvidence] = useState('');
  const [path, setPath] = useState('');
  const [validation, setValidation] = useState<FailoverValidation | null>(null);
  const [error, setError] = useState<string | null>(null);
  const targets = (group.members ?? []).filter((m) => m.role === 'Secondary');
  const ready = !!target && (planned || (!!method && evidence.trim().length >= 10));

  const validate = async () => {
    setError(null);
    try { setValidation(await api.validateFailover(group.id, target, planned)); } catch (e) { setError(errorText(e)); }
  };
  const submit = async () => {
    setError(null);
    try {
      await api.requestFailover({
        groupId: group.id, targetServerId: target, planned, fencingMethod: planned ? null : method,
        fencingEvidence: planned ? null : evidence.trim(), formerPrimaryShippingPath: path.trim() || null,
      });
      onDone();
    } catch (e) { setError(errorText(e)); }
  };

  return (
    <Dialog open={open} onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>Novo failover em {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <FormControlLabel control={<Checkbox checked={planned} onChange={(e) => { setPlanned(e.target.checked); setValidation(null); }} />}
            label="Troca planejada (primário no ar: tail-log, sem perda)" />
          <TextField select label="Servidor de destino" value={target} onChange={(e) => { setTarget(e.target.value); setValidation(null); }}
            slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
            <option value="">Selecione</option>
            {targets.map((m) => <option key={m.serverId} value={m.serverId}>{m.serverName}</option>)}
          </TextField>
          {!planned && (
            <>
              <Alert severity="warning">
                Failover não planejado: confirme que o primário atual não aceita mais escrita (D7). Sem isso há risco de dois primários.
              </Alert>
              <TextField select label="Método de isolamento" value={method} onChange={(e) => setMethod(e.target.value)}
                slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
                <option value="">Selecione</option>
                {fencingMethods.map((m) => <option key={m.value} value={m.value}>{m.label}</option>)}
              </TextField>
              <TextField label="Evidência do isolamento" value={evidence} onChange={(e) => setEvidence(e.target.value)} multiline minRows={2}
                helperText="Ex.: chamado, print do console, regra de firewall (mínimo 10 caracteres)" />
            </>
          )}
          <TextField label="Pasta de entrega no antigo primário" value={path} onChange={(e) => setPath(e.target.value)}
            helperText="Para o antigo primário virar réplica depois. Opcional." />
          {validation && (
            <Alert severity={validation.allowed ? 'success' : 'warning'}>
              {validation.allowed ? 'Pode prosseguir.' : validation.reasons.join(' ')}
              {' '}Perda estimada: {validation.potentialLossSeconds == null ? 'desconhecida' : formatLag(validation.potentialLossSeconds)}.
              {validation.recoveryPoint && ` Ponto de recuperação da réplica: ${formatDateTime(validation.recoveryPoint)}.`}
            </Alert>
          )}
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        <Button onClick={validate} disabled={!target}>Validar</Button>
        <Button variant="contained" color="warning" onClick={submit} disabled={!ready}>Solicitar</Button>
      </DialogActions>
    </Dialog>
  );
}

function RebuildDialog({ member, group, api, onClose, onDone }: {
  member: SyncMember; group: SyncGroup; api: FailoverApi; onClose: () => void; onDone: () => void;
}) {
  const [path, setPath] = useState(member.shippingPath ?? '');
  const [error, setError] = useState<string | null>(null);
  const submit = async () => {
    setError(null);
    try { await api.requestRebuild(group.id, member.serverId, path.trim()); onDone(); } catch (e) { setError(errorText(e)); }
  };
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>Reconstruir {member.serverName}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Alert severity="info">
            Os bancos de {member.serverName} são copiados para a pasta preserved/ (transações divergentes) e removidos. Depois ele volta
            como réplica de {group.primaryServerName} a partir de um backup completo novo.
          </Alert>
          <TextField label="Pasta de entrega" value={path} onChange={(e) => setPath(e.target.value)} />
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        <Button variant="contained" onClick={submit} disabled={!path.trim()}>Reconstruir</Button>
      </DialogActions>
    </Dialog>
  );
}

function SettingsDialog({ group, servers, api, onClose, onDone }: {
  group: SyncGroup; servers: ServerSummary[]; api: FailoverApi; onClose: () => void; onDone: () => void;
}) {
  const members = group.members ?? [];
  const [endpoints, setEndpoints] = useState<Record<string, string>>(
    Object.fromEntries(members.map((m) => [m.serverId, m.sqlEndpoint ?? ''])));
  const [witnesses, setWitnesses] = useState<string[]>((group.witnesses ?? []).map((w) => w.serverId));
  const [error, setError] = useState<string | null>(null);
  const candidates = servers.filter((s) => !members.some((m) => m.serverId === s.id));
  const toggle = (id: string) => setWitnesses((w) => (w.includes(id) ? w.filter((x) => x !== id) : [...w, id]));
  const save = async () => {
    setError(null);
    try {
      await api.saveFailoverSettings(group.id, {
        endpoints: members.map((m) => ({ serverId: m.serverId, sqlEndpoint: (endpoints[m.serverId] ?? '').trim() })),
        witnessServerIds: witnesses,
      });
      onDone();
    } catch (e) { setError(errorText(e)); }
  };
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>Failover de {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="text.secondary">
            Endpoint SQL de cada membro (host:porta): é o que as testemunhas sondam e o endereço de escrita depois da troca.
          </Typography>
          {members.map((m) => (
            <TextField key={m.serverId} label={`Endpoint SQL de ${m.serverName}`} value={endpoints[m.serverId] ?? ''}
              onChange={(e) => setEndpoints({ ...endpoints, [m.serverId]: e.target.value })} />
          ))}
          <FormLabel>Testemunhas (votam no quórum; mínimo de 3 votantes contando o BIM)</FormLabel>
          <FormGroup>
            {candidates.map((s) => (
              <FormControlLabel key={s.id} control={<Checkbox checked={witnesses.includes(s.id)} onChange={() => toggle(s.id)} />} label={s.name} />
            ))}
          </FormGroup>
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        <Button variant="contained" onClick={save}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}

/** Failover manual, troca planejada e reconstrução (SDD §16). */
export function FailoverPage({ api, userEmail, canRequest, canApprove: canApproveOps, canManage, realtime }: Props) {
  const [groups, setGroups] = useState<SyncGroup[] | null>(null);
  const [groupId, setGroupId] = useState('');
  const [quorum, setQuorum] = useState<Quorum | null>(null);
  const [ops, setOps] = useState<Failover[]>([]);
  const [servers, setServers] = useState<ServerSummary[]>([]);
  const [dialog, setDialog] = useState<'request' | 'settings' | null>(null);
  const [rebuild, setRebuild] = useState<SyncMember | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const reload = useCallback(async () => {
    try {
      const g = await api.loadGroups();
      setGroups(g);
      const id = groupId || g[0]?.id || '';
      if (!groupId && id) setGroupId(id);
      if (!id) return;
      const [q, o] = await Promise.all([api.getQuorum(id), api.listFailovers(id)]);
      setQuorum(q);
      setOps(o);
    } catch (e) { setMessage(errorText(e)); }
  }, [api, groupId]);

  useEffect(() => { void reload(); }, [reload]);
  useEffect(() => { if (canManage) api.loadServers().then(setServers).catch(() => undefined); }, [api, canManage]);
  useEffect(() => {
    if (!realtime) return;
    const offs = [realtime.subscribe('failoverChanged', () => void reload()), realtime.subscribe('syncChanged', () => void reload())];
    return () => offs.forEach((off) => off());
  }, [realtime, reload]);

  const act = async (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel') => {
    try { await api.failoverAction(id, action); await reload(); } catch (e) { setMessage(errorText(e)); }
  };
  const done = (text: string) => { setDialog(null); setRebuild(null); setMessage(text); void reload(); };

  if (groups === null) return <Typography color="text.secondary">Carregando…</Typography>;
  if (groups.length === 0) return <Paper sx={{ p: 3 }}><Typography>Nenhum grupo de sincronização. Cadastre um em Sincronização.</Typography></Paper>;
  const group = groups.find((g) => g.id === groupId) ?? groups[0];

  return (
    <Stack spacing={2}>
      <Stack direction={{ xs: 'column', md: 'row' }} spacing={2} sx={{ alignItems: { md: 'center' } }}>
        <Typography variant="h5" sx={{ fontWeight: 700 }}>Failover</Typography>
        {groups.length > 1 && (
          <TextField select size="small" label="Grupo" value={group.id} onChange={(e) => setGroupId(e.target.value)}
            slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
            {groups.map((g) => <option key={g.id} value={g.id}>{g.name}</option>)}
          </TextField>
        )}
        <Box sx={{ flexGrow: 1 }} />
        {canManage && <Button onClick={() => setDialog('settings')}>Configurar</Button>}
        {canRequest && <Button variant="contained" color="warning" onClick={() => setDialog('request')}>Novo failover</Button>}
      </Stack>

      <Paper sx={{ p: 2 }}>
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={3}>
          <Box><Typography variant="caption" color="text.secondary">Grupo</Typography><Typography sx={{ fontWeight: 700 }}>{group.name}</Typography></Box>
          <Box><Typography variant="caption" color="text.secondary">Primário</Typography><Typography sx={{ fontWeight: 700 }}>{group.primaryServerName}</Typography></Box>
          <Box><Typography variant="caption" color="text.secondary">Geração</Typography><Typography sx={{ fontWeight: 700 }} data-testid="generation">{group.generation ?? 1}</Typography></Box>
          <Box><Typography variant="caption" color="text.secondary">Endpoint de escrita</Typography><Typography sx={{ fontWeight: 700 }} data-testid="write-endpoint">{group.writeEndpoint ?? '—'}</Typography></Box>
        </Stack>
        <Stack direction="row" spacing={1} sx={{ mt: 2, flexWrap: 'wrap', gap: 1 }}>
          {(group.members ?? []).map((m) => (
            <Stack key={m.memberId} direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
              <Chip color={roleColor(m.role)} label={`${m.serverName} · ${roleLabels[m.role] ?? m.role}`} />
              {canRequest && m.role === 'Fenced' && (
                <Button size="small" aria-label={`reconstruir ${m.serverName}`} onClick={() => setRebuild(m)}>Reconstruir</Button>
              )}
            </Stack>
          ))}
          {(group.witnesses ?? []).map((w) => <Chip key={w.serverId} variant="outlined" label={`${w.serverName} · Testemunha`} />)}
        </Stack>
      </Paper>

      <QuorumCard quorum={quorum} />

      <Typography variant="h6" sx={{ fontWeight: 700 }}>Operações</Typography>
      {ops.length === 0 && <Typography color="text.secondary">Nenhuma operação de failover neste grupo.</Typography>}
      {ops.map((o) => (
        <OperationCard key={o.id} op={o} userEmail={userEmail} canRequest={canRequest} canApproveOps={canApproveOps} onAction={act} />
      ))}

      {dialog === 'request' && (
        <RequestDialog open group={group} api={api} onClose={() => setDialog(null)}
          onDone={() => done('Pedido registrado. Outra pessoa precisa aprovar antes da execução.')} />
      )}
      {dialog === 'settings' && (
        <SettingsDialog group={group} servers={servers} api={api} onClose={() => setDialog(null)} onDone={() => done('Configuração salva.')} />
      )}
      {rebuild && (
        <RebuildDialog member={rebuild} group={group} api={api} onClose={() => setRebuild(null)}
          onDone={() => done('Reconstrução pedida. Precisa de aprovação.')} />
      )}
      <Snackbar open={!!message} autoHideDuration={6000} onClose={() => setMessage(null)} message={message} />
    </Stack>
  );
}
