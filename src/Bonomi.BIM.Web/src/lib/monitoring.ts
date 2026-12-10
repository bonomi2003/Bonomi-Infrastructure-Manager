import type { AuditFilter } from '../api/types';
import type { Tone } from './format';

const health: Record<string, string> = {
  Healthy: 'Saudável',
  Degraded: 'Degradado',
  Down: 'Fora do ar',
  Maintenance: 'Manutenção',
  Unknown: 'Sem dados',
};
export const healthLabel = (h: string): string => health[h] ?? h;

export function healthTone(h: string): Tone {
  switch (h) {
    case 'Healthy': return 'success';
    case 'Degraded':
    case 'Maintenance': return 'warning';
    case 'Down': return 'error';
    default: return 'info';
  }
}

const kinds: Record<string, string> = { Live: 'Liveness', Ready: 'Readiness', Startup: 'Startup', Dependencies: 'Dependências' };
export const endpointKindLabel = (k: string): string => kinds[k] ?? k;

const levels: Record<string, string> = { Normal: 'Normal', Warning: 'Atenção', Critical: 'Crítico' };
export const levelLabel = (l: string): string => levels[l] ?? l;
export const levelTone = (l: string): Tone => (l === 'Critical' ? 'error' : l === 'Warning' ? 'warning' : 'success');

const incidentStatuses: Record<string, string> = { Open: 'Aberto', Acknowledged: 'Assumido', Resolved: 'Encerrado' };
export const incidentStatusLabel = (s: string): string => incidentStatuses[s] ?? s;
export const incidentStatusTone = (s: string): Tone => (s === 'Resolved' ? 'success' : s === 'Acknowledged' ? 'info' : 'error');

export const incidentLabel = (n: number): string => `INC-${String(n).padStart(4, '0')}`;

/** Duração curta legível: 45 s, 3 min, 1 h 05 min, 2 d 3 h. */
export function formatDuration(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || Number.isNaN(seconds)) return '—';
  const s = Math.max(0, Math.round(seconds));
  if (s < 60) return `${s} s`;
  if (s < 3600) return `${Math.floor(s / 60)} min`;
  if (s < 86_400) {
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    return m ? `${h} h ${String(m).padStart(2, '0')} min` : `${h} h`;
  }
  const d = Math.floor(s / 86_400);
  const h = Math.floor((s % 86_400) / 3600);
  return h ? `${d} d ${h} h` : `${d} d`;
}

export function formatAvailability(p: number | null | undefined): string {
  if (p === null || p === undefined || Number.isNaN(p)) return '—';
  return `${p.toFixed(p >= 99.95 && p < 100 ? 2 : p === 100 ? 0 : 2).replace('.', ',')}%`;
}

/** Dias até o certificado expirar (negativo = expirado). */
export function certificateDaysLeft(expiresAt: string | null, now: Date = new Date()): number | null {
  if (!expiresAt) return null;
  return Math.floor((new Date(expiresAt).getTime() - now.getTime()) / 86_400_000);
}

const ruleUnits: Record<string, string> = {
  'cpu.sustained': '%', 'memory.used': '%', 'disk.used': '%', 'agent.silence': 's', 'sync.lag': 's', 'health.failures': 'falhas',
  'ssl.expiry': 'dias', 'sqlexpress.usage': '%', 'backup.failure': 'falhas',
};
export const ruleUnit = (key: string): string => ruleUnits[key] ?? '';

/** Campos de cada canal; o segredo é separado e nunca volta da API. */
export const channelFields: Record<string, { key: string; label: string; required: boolean }[]> = {
  Email: [
    { key: 'host', label: 'Servidor SMTP', required: true },
    { key: 'port', label: 'Porta', required: true },
    { key: 'useTls', label: 'TLS (true/false)', required: false },
    { key: 'user', label: 'Usuário', required: false },
    { key: 'from', label: 'Remetente', required: true },
    { key: 'to', label: 'Destinatários (separados por vírgula)', required: true },
  ],
  Telegram: [{ key: 'chatId', label: 'Chat ID', required: true }],
  Webhook: [{ key: 'url', label: 'URL (https)', required: true }],
  /** RF129 (SDD §27): Evolution API v2. */
  WhatsApp: [
    { key: 'baseUrl', label: 'URL da Evolution API (https)', required: true },
    { key: 'instance', label: 'Instância', required: true },
    { key: 'to', label: 'Destinos (números com DDI ou grupos @g.us, separados por vírgula)', required: true },
  ],
};
export const channelSecretLabel: Record<string, string> = { Email: 'Senha SMTP', Telegram: 'Token do bot', Webhook: 'Segredo HMAC', WhatsApp: 'API key' };
export const channelLabel: Record<string, string> = { Email: 'E-mail', Telegram: 'Telegram', Webhook: 'Webhook', WhatsApp: 'WhatsApp (Evolution API)' };

export function missingChannelFields(kind: string, settings: Record<string, string>): string[] {
  return (channelFields[kind] ?? []).filter((f) => f.required && !settings[f.key]?.trim()).map((f) => f.label);
}

/** Query string da auditoria sem campos vazios. */
export function auditQuery(f: AuditFilter): string {
  const p = new URLSearchParams();
  for (const [k, v] of Object.entries(f)) if (v !== undefined && v !== null && String(v).trim() !== '') p.set(k, String(v).trim());
  const s = p.toString();
  return s ? `?${s}` : '';
}
