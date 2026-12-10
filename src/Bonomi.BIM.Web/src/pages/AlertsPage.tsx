import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import FormControlLabel from '@mui/material/FormControlLabel';
import Paper from '@mui/material/Paper';
import Snackbar from '@mui/material/Snackbar';
import Stack from '@mui/material/Stack';
import Switch from '@mui/material/Switch';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { AlertRule, NotificationChannel, NotificationDelivery, SaveChannel } from '../api/types';
import { formatDateTime } from '../lib/databases';
import { channelFields, channelLabel, channelSecretLabel, missingChannelFields, ruleUnit } from '../lib/monitoring';

export interface AlertsApi {
  listAlertRules: () => Promise<AlertRule[]>;
  updateAlertRule: (key: string, body: { warning: number; critical: number; consecutiveSamples: number; enabled: boolean }) => Promise<AlertRule>;
  listChannels: () => Promise<NotificationChannel[]>;
  saveChannel: (kind: string, body: SaveChannel) => Promise<NotificationChannel>;
  testChannel: (kind: string) => Promise<{ ok: boolean; error: string | null }>;
  listDeliveries: () => Promise<NotificationDelivery[]>;
}

interface Props {
  api: AlertsApi;
  /** alerts.manage: editar regras e canais. Sem ela a página só lista as regras. */
  canManage: boolean;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));
const kinds = ['Email', 'Telegram', 'WhatsApp', 'Webhook'];

function RuleRow({ rule, canManage, onSave }: { rule: AlertRule; canManage: boolean; onSave: (r: AlertRule) => Promise<void> }) {
  const [draft, setDraft] = useState(rule);
  useEffect(() => setDraft(rule), [rule]);
  const dirty = draft.warning !== rule.warning || draft.critical !== rule.critical || draft.consecutiveSamples !== rule.consecutiveSamples
    || draft.enabled !== rule.enabled;
  const num = (field: 'warning' | 'critical' | 'consecutiveSamples', label: string) => (
    <TextField size="small" type="number" value={draft[field]} disabled={!canManage} sx={{ width: 100 }}
      slotProps={{ htmlInput: { 'aria-label': `${label} de ${rule.name}` } }}
      onChange={(e) => setDraft({ ...draft, [field]: Number(e.target.value) })} />
  );
  return (
    <TableRow>
      <TableCell>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{rule.name}</Typography>
        <Typography variant="caption" color="text.secondary">{rule.key}{rule.lowerIsWorse ? ' · menor é pior' : ''}</Typography>
      </TableCell>
      <TableCell>{num('warning', 'Atenção')} <Typography variant="caption">{ruleUnit(rule.key)}</Typography></TableCell>
      <TableCell>{num('critical', 'Crítico')} <Typography variant="caption">{ruleUnit(rule.key)}</Typography></TableCell>
      <TableCell>{num('consecutiveSamples', 'Amostras')}</TableCell>
      <TableCell>
        <Switch checked={draft.enabled} disabled={!canManage} onChange={(e) => setDraft({ ...draft, enabled: e.target.checked })}
          slotProps={{ input: { 'aria-label': `Ativa ${rule.name}` } }} />
      </TableCell>
      <TableCell>
        {canManage && <Button size="small" disabled={!dirty} onClick={() => void onSave(draft)}>Salvar</Button>}
      </TableCell>
    </TableRow>
  );
}

function ChannelCard({ kind, channel, onSave, onTest }: {
  kind: string; channel: NotificationChannel | undefined;
  onSave: (kind: string, body: SaveChannel) => Promise<void>; onTest: (kind: string) => Promise<void>;
}) {
  const [enabled, setEnabled] = useState(channel?.enabled ?? false);
  const [settings, setSettings] = useState<Record<string, string>>(channel?.settings ?? {});
  const [secret, setSecret] = useState('');
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    setEnabled(channel?.enabled ?? false);
    setSettings(channel?.settings ?? {});
  }, [channel]);

  const save = async () => {
    const missing = enabled ? missingChannelFields(kind, settings) : [];
    if (missing.length) { setError(`Preencha: ${missing.join(', ')}.`); return; }
    setError(null);
    await onSave(kind, { enabled, settings, secret: secret ? secret : null });
    setSecret('');
  };

  return (
    <Paper sx={{ p: 2.5, flex: 1, minWidth: 280 }} data-testid={`channel-${kind}`}>
      <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', mb: 1 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>{channelLabel[kind]}</Typography>
        <FormControlLabel control={<Switch checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />} label="Ativo" />
      </Stack>
      <Stack spacing={1.5}>
        {error && <Alert severity="error">{error}</Alert>}
        {channelFields[kind].map((f) => (
          <TextField key={f.key} size="small" label={f.label} required={f.required} value={settings[f.key] ?? ''}
            onChange={(e) => setSettings({ ...settings, [f.key]: e.target.value })} />
        ))}
        <TextField size="small" type="password" label={channelSecretLabel[kind]} value={secret} onChange={(e) => setSecret(e.target.value)}
          helperText={channel?.secretConfigured ? 'Configurado. Deixe em branco para manter.' : 'Não configurado.'} />
        {channel?.lastError && <Typography variant="caption" color="error">Último erro: {channel.lastError}</Typography>}
        {channel?.lastSentAt && <Typography variant="caption" color="text.secondary">Último envio: {formatDateTime(channel.lastSentAt)}</Typography>}
        <Stack direction="row" spacing={1}>
          <Button variant="contained" onClick={() => void save()}>Salvar</Button>
          <Button disabled={!channel?.enabled} onClick={() => void onTest(kind)}>Enviar teste</Button>
        </Stack>
      </Stack>
    </Paper>
  );
}

export function AlertsPage({ api, canManage }: Props) {
  const [rules, setRules] = useState<AlertRule[] | null>(null);
  const [channels, setChannels] = useState<NotificationChannel[]>([]);
  const [deliveries, setDeliveries] = useState<NotificationDelivery[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<{ text: string; severity: 'success' | 'error' } | null>(null);

  const refresh = useCallback(async () => {
    try {
      setRules(await api.listAlertRules());
      if (canManage) {
        const [c, d] = await Promise.all([api.listChannels(), api.listDeliveries()]);
        setChannels(c);
        setDeliveries(d);
      }
      setError(null);
    } catch (e) {
      setError(errorText(e));
    }
  }, [api, canManage]);

  useEffect(() => { void refresh(); }, [refresh]);

  const run = async (ok: string, work: () => Promise<unknown>) => {
    try {
      await work();
      setNotice({ text: ok, severity: 'success' });
      await refresh();
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  const saveRule = (r: AlertRule) => run(`${r.name}: regra salva.`, () =>
    api.updateAlertRule(r.key, { warning: r.warning, critical: r.critical, consecutiveSamples: r.consecutiveSamples, enabled: r.enabled }));
  const saveChannel = (kind: string, body: SaveChannel) => run(`${channelLabel[kind]}: canal salvo.`, () => api.saveChannel(kind, body));
  const testChannel = async (kind: string) => {
    try {
      const r = await api.testChannel(kind);
      setNotice(r.ok ? { text: `${channelLabel[kind]}: teste enviado.`, severity: 'success' }
        : { text: `${channelLabel[kind]}: ${r.error ?? 'falhou'}`, severity: 'error' });
      await refresh();
    } catch (e) {
      setNotice({ text: errorText(e), severity: 'error' });
    }
  };

  return (
    <Box>
      <Box sx={{ mb: 2 }}>
        <Typography variant="h5" sx={{ fontWeight: 700 }}>Alertas</Typography>
        <Typography variant="body1" color="text.secondary">Limites das regras, canais de notificação e envios</Typography>
      </Box>
      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar os alertas ({error}).</Alert>}

      <Paper sx={{ p: 2, mb: 2, overflowX: 'auto' }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 700, mb: 1 }}>Regras</Typography>
        <Table size="small" aria-label="regras">
          <TableHead>
            <TableRow>
              <TableCell>Regra</TableCell>
              <TableCell>Atenção</TableCell>
              <TableCell>Crítico</TableCell>
              <TableCell>Amostras seguidas</TableCell>
              <TableCell>Ativa</TableCell>
              <TableCell />
            </TableRow>
          </TableHead>
          <TableBody>
            {rules?.map((r) => <RuleRow key={r.key} rule={r} canManage={canManage} onSave={saveRule} />)}
          </TableBody>
        </Table>
      </Paper>

      {canManage && (
        <>
          <Typography variant="subtitle1" sx={{ fontWeight: 700, mb: 1 }}>Canais</Typography>
          <Stack direction={{ xs: 'column', lg: 'row' }} spacing={2} sx={{ mb: 2 }}>
            {kinds.map((k) => (
              <ChannelCard key={k} kind={k} channel={channels.find((c) => c.kind === k)} onSave={saveChannel} onTest={testChannel} />
            ))}
          </Stack>

          <Paper sx={{ p: 2 }}>
            <Typography variant="subtitle1" sx={{ fontWeight: 700, mb: 1 }}>Envios recentes</Typography>
            {deliveries.length === 0 ? (
              <Typography variant="body2" color="text.secondary">Nenhum envio ainda.</Typography>
            ) : (
              <Table size="small" aria-label="envios">
                <TableHead>
                  <TableRow>
                    <TableCell>Quando</TableCell><TableCell>Canal</TableCell><TableCell>Assunto</TableCell>
                    <TableCell>Estado</TableCell><TableCell align="right">Tentativas</TableCell><TableCell>Erro</TableCell>
                  </TableRow>
                </TableHead>
                <TableBody>
                  {deliveries.map((d) => (
                    <TableRow key={d.id}>
                      <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(d.createdAt)}</TableCell>
                      <TableCell>{channelLabel[d.channel] ?? d.channel}</TableCell>
                      <TableCell>{d.subject}</TableCell>
                      <TableCell>
                        <Chip size="small" variant="outlined" color={d.status === 'Sent' ? 'success' : d.status === 'Failed' ? 'error' : 'warning'}
                          label={d.status === 'Sent' ? 'Enviado' : d.status === 'Failed' ? 'Falhou' : 'Pendente'} />
                      </TableCell>
                      <TableCell align="right">{d.attempts}</TableCell>
                      <TableCell>{d.lastError ?? ''}</TableCell>
                    </TableRow>
                  ))}
                </TableBody>
              </Table>
            )}
          </Paper>
        </>
      )}

      <Snackbar open={!!notice} autoHideDuration={5000} onClose={() => setNotice(null)}>
        {notice ? <Alert severity={notice.severity} onClose={() => setNotice(null)}>{notice.text}</Alert> : undefined}
      </Snackbar>
    </Box>
  );
}
