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
import type { AutomaticFailover, AutomaticFailoverSettings, CreateFailover, Failover, FailoverSettings, FailoverValidation, Quorum, ServerSummary, SqlRouting, SyncGroup, SyncMember } from '../api/types';
import type { RealtimeSource } from '../api/realtime';
import { formatDateTime } from '../lib/databases';
import { formatLag } from '../lib/sync';
import {
  canApprove, canExecute, failoverKindLabel, failoverStatusLabel, failoverStatusTone, fencingMethodLabel, fencingMethods, isOwnRequest, stepLabel, stepStatusLabel,
} from '../lib/failover';

import { MfaCodeDialog } from '../components/MfaCodeDialog';
import { SqlRoutingCard, SqlRoutingDialog } from '../components/SqlRoutingCard';
import { RehearsalDialog, type RehearsalApi } from '../components/RehearsalDialog';

export interface FailoverApi {
  loadGroups: () => Promise<SyncGroup[]>;
  loadServers: () => Promise<ServerSummary[]>;
  getQuorum: (groupId: string) => Promise<Quorum>;
  listFailovers: (groupId?: string) => Promise<Failover[]>;
  validateFailover: (groupId: string, targetServerId: string, planned: boolean) => Promise<FailoverValidation>;
  requestFailover: (body: CreateFailover) => Promise<Failover>;
  requestRebuild: (groupId: string, serverId: string, shippingPath: string) => Promise<Failover>;
  failoverAction: (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel', mfaCode?: string) => Promise<Failover>;
  saveFailoverSettings: (groupId: string, body: FailoverSettings) => Promise<unknown>;
  saveSingleOperator?: (groupId: string, enabled: boolean, mfaCode?: string) => Promise<unknown>;
  getSqlRouting?: (groupId: string) => Promise<SqlRouting>;
  saveSqlRouting?: (groupId: string, port: number, serverIds: string[]) => Promise<SqlRouting>;
  getAutomaticFailover?: (groupId: string) => Promise<AutomaticFailover>;
  saveAutomaticFailover?: (groupId: string, body: AutomaticFailoverSettings) => Promise<AutomaticFailover>;
  rehearseFailover?: RehearsalApi['rehearseFailover'];
  listRehearsals?: RehearsalApi['listRehearsals'];
}

interface Props {
  api: FailoverApi;
  userEmail: string;
  userId?: string;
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

function OperationCard({ op, userEmail, userId, singleOperator, canRequest, canApproveOps, onAction }: {
  op: Failover; userEmail: string; userId?: string; singleOperator: boolean; canRequest: boolean; canApproveOps: boolean; onAction: (id: string, a: 'approve' | 'execute' | 'resume' | 'cancel') => void;
}) {
  const own = isOwnRequest(op, userEmail, userId);
  return (
    <Paper sx={{ p: 2 }} data-testid={`failover-${op.id}`}>
      <Stack direction={{ xs: 'column', md: 'row' }} spacing={1} sx={{ alignItems: { md: 'center' }, mb: 1 }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{failoverKindLabel(op.kind)} para {op.targetServerName}</Typography>
        <Chip size="small" color={failoverStatusTone(op.status)} label={failoverStatusLabel(op.status)} />
        {op.isAutomatic && <Chip size="small" color="secondary" variant="outlined" label="Automático" />}
        <Box sx={{ flexGrow: 1 }} />
        {canApprove(op, userEmail, canApproveOps, singleOperator, userId) && (
          <Button size="small" variant="contained" onClick={() => onAction(op.id, 'approve')}>{own ? 'Aprovar com MFA' : 'Aprovar'}</Button>
        )}
        {canRequest && canExecute(op) && <Button size="small" variant="contained" color="warning" onClick={() => onAction(op.id, 'execute')}>Executar</Button>}
        {canRequest && op.status === 'Blocked' && <Button size="small" variant="contained" onClick={() => onAction(op.id, 'resume')}>Retomar</Button>}
        {canRequest && (op.status === 'AwaitingApproval' || op.status === 'Blocked') && (
          <Button size="small" color="inherit" onClick={() => onAction(op.id, 'cancel')}>Cancelar</Button>
        )}
      </Stack>
      <Typography variant="body2" color="text.secondary">
        Pedido por {op.requestedBy} em {formatDateTime(op.requestedAt)} · geração {op.baseGeneration}
        {op.approvedBy && ` · aprovado por ${op.approvedBy}${op.selfApproved ? ' (operador único, com MFA)' : ''}`}
        {op.approvalExpiresAt && op.status === 'AwaitingApproval' && ` (válido até ${formatDateTime(op.approvalExpiresAt)})`}
      </Typography>
      {own && !singleOperator && op.status === 'AwaitingApproval' && !op.approvedBy && (
        <Alert severity="info" sx={{ my: 1 }}>
          Você pediu esta operação. Outra conta precisa aprovar{canApproveOps ? ', ou ligue o modo operador único acima' : ''}.
        </Alert>
      )}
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
            helperText="Para o antigo primário virar réplica depois. Opcional; com envio direto configurado, deixe em branco." />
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
  const direct = !!member.agentEndpoint;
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
          {direct
            ? <Alert severity="success">{`Envio direto para ${member.agentEndpoint}: não precisa de pasta compartilhada.`}</Alert>
            : <TextField label="Pasta de entrega" value={path} onChange={(e) => setPath(e.target.value)} />}
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Fechar</Button>
        <Button variant="contained" onClick={submit} disabled={!direct && !path.trim()}>Reconstruir</Button>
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
  const [agents, setAgents] = useState<Record<string, string>>(
    Object.fromEntries(members.map((m) => [m.serverId, m.agentEndpoint ?? ''])));
  const [witnesses, setWitnesses] = useState<string[]>((group.witnesses ?? []).map((w) => w.serverId));
  const [error, setError] = useState<string | null>(null);
  const candidates = servers.filter((s) => !members.some((m) => m.serverId === s.id));
  const toggle = (id: string) => setWitnesses((w) => (w.includes(id) ? w.filter((x) => x !== id) : [...w, id]));
  const save = async () => {
    setError(null);
    try {
      await api.saveFailoverSettings(group.id, {
        endpoints: members.map((m) => {
          const agent = (agents[m.serverId] ?? '').trim();
          const e = { serverId: m.serverId, sqlEndpoint: (endpoints[m.serverId] ?? '').trim() };
          return agent ? { ...e, agentEndpoint: agent } : e;
        }),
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
          <Typography variant="body2" color="text.secondary">
            Envio direto entre agentes (opcional): host:porta do recebedor de cada agente. Com ele, a troca planejada e a reconstrução
            não precisam de pasta compartilhada.
          </Typography>
          {members.map((m) => (
            <TextField key={`a-${m.serverId}`} label={`Endereço do agente de ${m.serverName}`} value={agents[m.serverId] ?? ''}
              placeholder="agente:8444" onChange={(e) => setAgents({ ...agents, [m.serverId]: e.target.value })} />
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

const automaticStates: Record<string, { label: string; color: 'default' | 'success' | 'warning' | 'error' | 'info' }> = {
  Disabled: { label: 'Desligado', color: 'default' },
  Monitoring: { label: 'Monitorando', color: 'success' },
  Suspect: { label: 'Suspeita de queda', color: 'warning' },
  Blocked: { label: 'Bloqueado', color: 'error' },
  Triggered: { label: 'Failover disparado', color: 'info' },
};

/** Estado ao vivo do failover automático (SDD §22.3). */
function AutomaticCard({ auto, canChange, onConfigure }: { auto: AutomaticFailover | null; canChange: boolean; onConfigure: () => void }) {
  if (!auto) return null;
  const st = automaticStates[auto.state] ?? { label: auto.state, color: 'default' as const };
  return (
    <Paper sx={{ p: 2 }} data-testid="automatic-card">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>Failover automático</Typography>
        <Chip size="small" color={st.color} label={st.label} data-testid="automatic-state" />
        <Box sx={{ flexGrow: 1 }} />
        {canChange && <Button size="small" onClick={onConfigure}>Política automática</Button>}
      </Stack>
      {!auto.enabled && (
        <Typography variant="body2" color="text.secondary">
          Desligado: failover só com pedido e aprovação. Ligado, o BIM promove sozinho quando todos os votantes confirmam a queda.
        </Typography>
      )}
      {auto.enabled && (
        <Stack spacing={0.5}>
          <Typography variant="body2" color="text.secondary">
            Detecção {auto.detectionSeconds} s · perda máxima {auto.maxDataLossSeconds} s · intervalo mínimo {auto.cooldownMinutes} min
            {auto.enabledBy && ` · ligado por ${auto.enabledBy}`}{auto.enabledAt && ` em ${formatDateTime(auto.enabledAt)}`}
          </Typography>
          {auto.state === 'Suspect' && (
            <Alert severity="warning">
              Todos os votantes dizem que o primário caiu. Primário foi pedido para se isolar
              {auto.primarySelfFenced ? ' e já confirmou' : ''}. Failover
              {auto.targetServerName ? ` para ${auto.targetServerName}` : ''} em {auto.secondsRemaining ?? 0} s se a queda continuar.
            </Alert>
          )}
          {auto.state === 'Blocked' && (
            <Alert severity="error">Não vai promover sozinho: {auto.reasons.join('; ')}.</Alert>
          )}
          {auto.state === 'Triggered' && <Alert severity="info">Failover automático em andamento{auto.targetServerName ? ` para ${auto.targetServerName}` : ''}.</Alert>}
        </Stack>
      )}
    </Paper>
  );
}

function AutomaticDialog({ group, auto, api, onClose, onDone }: {
  group: SyncGroup; auto: AutomaticFailover; api: FailoverApi; onClose: () => void; onDone: (enabled: boolean) => void;
}) {
  const [enabled, setEnabled] = useState(auto.enabled);
  const [detection, setDetection] = useState(String(auto.detectionSeconds));
  const [loss, setLoss] = useState(String(auto.maxDataLossSeconds));
  const [cooldown, setCooldown] = useState(String(auto.cooldownMinutes));
  const [target, setTarget] = useState(auto.preferredTargetServerId ?? '');
  const [error, setError] = useState<string | null>(null);
  const secondaries = (group.members ?? []).filter((m) => m.role === 'Secondary');
  const save = async () => {
    setError(null);
    try {
      await api.saveAutomaticFailover!(group.id, {
        enabled, detectionSeconds: Number(detection), maxDataLossSeconds: Number(loss), cooldownMinutes: Number(cooldown),
        preferredTargetServerId: target || null,
      });
      onDone(enabled);
    } catch (e) { setError(errorText(e)); }
  };
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>Failover automático · {group.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Alert severity="info">
            Ligar é aprovar com antecedência. O BIM só promove com todos os votantes (BIM, secundários e testemunhas) confirmando a queda pelo tempo de
            detecção, e só depois de o primário se isolar ou ficar calado além do arrendamento. Depois de um failover automático o grupo volta para manual.
          </Alert>
          <FormControlLabel control={<Checkbox checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />} label="Ligar failover automático" />
          <TextField type="number" label="Tempo de detecção (s)" value={detection} onChange={(e) => setDetection(e.target.value)} disabled={!enabled}
            helperText="30 a 900 s de queda confirmada antes de agir" slotProps={{ htmlInput: { min: 30, max: 900 } }} />
          <TextField type="number" label="Perda máxima aceita (s)" value={loss} onChange={(e) => setLoss(e.target.value)} disabled={!enabled}
            helperText="Réplica mais atrasada que isso não é promovida" slotProps={{ htmlInput: { min: 0, max: 3600 } }} />
          <TextField type="number" label="Intervalo mínimo entre failovers (min)" value={cooldown} onChange={(e) => setCooldown(e.target.value)} disabled={!enabled}
            slotProps={{ htmlInput: { min: 10, max: 1440 } }} />
          <TextField select label="Alvo preferido" value={target} onChange={(e) => setTarget(e.target.value)} disabled={!enabled}
            slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}>
            <option value="">Réplica mais atualizada</option>
            {secondaries.map((m) => <option key={m.serverId} value={m.serverId}>{m.serverName}</option>)}
          </TextField>
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" onClick={() => void save()}>Salvar</Button>
      </DialogActions>
    </Dialog>
  );
}

/** Modo operador único (SDD §39). */
function SingleOperatorCard({ group, canChange, onEnable, onDisable }: { group: SyncGroup; canChange: boolean; onEnable: () => void; onDisable: () => void }) {
  const on = !!group.singleOperatorEnabledAt;
  return (
    <Paper sx={{ p: 2 }} data-testid="single-operator">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>Operador único</Typography>
        <Chip size="small" color={on ? 'warning' : 'default'} label={on ? 'Ligado' : 'Desligado'} />
        <Box sx={{ flexGrow: 1 }} />
        {canChange && (on
          ? <Button size="small" onClick={onDisable}>Desligar operador único</Button>
          : <Button size="small" onClick={onEnable}>Ligar operador único</Button>)}
      </Stack>
      <Typography variant="body2" color="text.secondary">
        {on
          ? `Quem pede pode aprovar o próprio pedido com um código MFA, sem conferência por outra conta. Ligado por ${group.singleOperatorEnabledBy} em ${formatDateTime(group.singleOperatorEnabledAt!)}.`
          : 'Desligado: quem pede não aprova. Outra conta com perfil Aprovador ou SuperAdmin precisa aprovar.'}
      </Typography>
    </Paper>
  );
}

/** Failover manual, troca planejada e reconstrução (SDD §16). */
export function FailoverPage({ api, userEmail, userId, canRequest, canApprove: canApproveOps, canManage, realtime }: Props) {
  const [groups, setGroups] = useState<SyncGroup[] | null>(null);
  const [groupId, setGroupId] = useState('');
  const [quorum, setQuorum] = useState<Quorum | null>(null);
  const [ops, setOps] = useState<Failover[]>([]);
  const [servers, setServers] = useState<ServerSummary[]>([]);
  const [dialog, setDialog] = useState<'request' | 'settings' | 'automatic' | 'rehearsal' | 'routing' | null>(null);
  const [routing, setRouting] = useState<SqlRouting | null>(null);
  const [auto, setAuto] = useState<AutomaticFailover | null>(null);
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
      if (api.getSqlRouting) setRouting(await api.getSqlRouting(id).catch(() => null));
      if (api.getAutomaticFailover) setAuto(await api.getAutomaticFailover(id).catch(() => null));
    } catch (e) { setMessage(errorText(e)); }
  }, [api, groupId]);

  useEffect(() => { void reload(); }, [reload]);
  useEffect(() => { if (canManage) api.loadServers().then(setServers).catch(() => undefined); }, [api, canManage]);
  useEffect(() => {
    if (!realtime) return;
    const offs = [realtime.subscribe('failoverChanged', () => void reload()), realtime.subscribe('syncChanged', () => void reload())];
    return () => offs.forEach((off) => off());
  }, [realtime, reload]);

  const [mfa, setMfa] = useState<{ kind: 'approve'; id: string } | { kind: 'enable' } | null>(null);
  const act = async (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel') => {
    const op = ops.find((o) => o.id === id);
    if (action === 'approve' && op && isOwnRequest(op, userEmail, userId)) { setMfa({ kind: 'approve', id }); return; }
    try { await api.failoverAction(id, action); await reload(); } catch (e) { setMessage(errorText(e)); }
  };
  const done = (text: string) => { setDialog(null); setRebuild(null); setMessage(text); void reload(); };

  if (groups === null) return <Typography color="text.secondary">Carregando…</Typography>;
  if (groups.length === 0) return <Paper sx={{ p: 3 }}><Typography>Nenhum grupo de sincronização. Cadastre um em Sincronização.</Typography></Paper>;
  const group = groups.find((g) => g.id === groupId) ?? groups[0];

  const singleOperator = !!group.singleOperatorEnabledAt;
  const disableSingle = async () => {
    try { await api.saveSingleOperator!(group.id, false); done('Modo operador único desligado.'); } catch (e) { setMessage(errorText(e)); }
  };
  const confirmMfa = async (code: string) => {
    if (mfa?.kind === 'approve') await api.failoverAction(mfa.id, 'approve', code);
    else await api.saveSingleOperator!(group.id, true, code);
    const text = mfa?.kind === 'approve' ? 'Aprovado. Execute em até 15 minutos.' : 'Modo operador único ligado.';
    setMfa(null);
    done(text);
  };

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
        {canRequest && api.rehearseFailover && <Button variant="outlined" onClick={() => setDialog('rehearsal')}>Ensaiar</Button>}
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
      <SqlRoutingCard routing={routing} canChange={canManage && !!api.saveSqlRouting} onConfigure={() => setDialog('routing')} />
      <AutomaticCard auto={auto} canChange={canManage && canApproveOps && !!api.saveAutomaticFailover} onConfigure={() => setDialog('automatic')} />
      <SingleOperatorCard group={group} canChange={canManage && canApproveOps && !!api.saveSingleOperator}
        onEnable={() => setMfa({ kind: 'enable' })} onDisable={() => void disableSingle()} />

      <Typography variant="h6" sx={{ fontWeight: 700 }}>Operações</Typography>
      {ops.length === 0 && <Typography color="text.secondary">Nenhuma operação de failover neste grupo.</Typography>}
      {ops.map((o) => (
        <OperationCard key={o.id} op={o} userEmail={userEmail} userId={userId} singleOperator={singleOperator} canRequest={canRequest} canApproveOps={canApproveOps} onAction={act} />
      ))}

      {dialog === 'request' && (
        <RequestDialog open group={group} api={api} onClose={() => setDialog(null)}
          onDone={() => done(singleOperator ? 'Pedido registrado. Aprove com o código MFA antes de executar.' : 'Pedido registrado. Outra pessoa precisa aprovar antes da execução.')} />
      )}
      {dialog === 'settings' && (
        <SettingsDialog group={group} servers={servers} api={api} onClose={() => setDialog(null)} onDone={() => done('Configuração salva.')} />
      )}
      {dialog === 'routing' && routing && (
        <SqlRoutingDialog groupName={group.name} routing={routing} servers={servers} onClose={() => setDialog(null)}
          onSave={async (port, ids) => { await api.saveSqlRouting!(group.id, port, ids); done(ids.length > 0 ? 'Endereço SQL fixo salvo.' : 'Endereço SQL fixo desligado.'); }} />
      )}
      {dialog === 'automatic' && auto && (
        <AutomaticDialog group={group} auto={auto} api={api} onClose={() => setDialog(null)}
          onDone={(on) => done(on ? 'Failover automático ligado.' : 'Failover automático desligado.')} />
      )}
      {dialog === 'rehearsal' && api.rehearseFailover && api.listRehearsals && (
        <RehearsalDialog group={group} api={{ rehearseFailover: api.rehearseFailover, listRehearsals: api.listRehearsals }} onClose={() => setDialog(null)} />
      )}
      {rebuild && (
        <RebuildDialog member={rebuild} group={group} api={api} onClose={() => setRebuild(null)}
          onDone={() => done('Reconstrução pedida. Precisa de aprovação.')} />
      )}
      {mfa && (
        <MfaCodeDialog title={mfa.kind === 'approve' ? 'Aprovar o próprio pedido' : 'Ligar o modo operador único'}
          text={mfa.kind === 'approve'
            ? 'Você pediu e vai aprovar esta operação sem a conferência de outra conta. Nada é executado agora: depois de aprovar, clique em Executar.'
            : 'Neste grupo, quem pede um failover, troca ou reconstrução poderá aprovar o próprio pedido com um código MFA. Tudo fica na auditoria.'}
          onConfirm={confirmMfa} onClose={() => setMfa(null)} />
      )}
      <Snackbar open={!!message} autoHideDuration={6000} onClose={() => setMessage(null)} message={message} />
    </Stack>
  );
}
