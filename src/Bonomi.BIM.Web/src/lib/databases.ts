import type { Tone } from './format';

const chainLabels: Record<string, string> = {
  Healthy: 'Íntegra',
  Broken: 'Quebrada',
  ForkMismatch: 'Fork divergente',
  NoFullBackup: 'Sem backup completo',
};

/** Banco de réplica (log shipping): fica em RESTORING e não tem cadeia de backups própria. */
export const isReplica = (d: { state: string }): boolean => d.state.toUpperCase() === 'RESTORING';

/**
 * Banco gerenciado pelo BIM (SDD §30, D55): backup automático ligado no painel, já com backup completo do BIM ou réplica.
 * Os outros bancos do servidor continuam monitorados, mas ficam ocultos por padrão na tela Bancos.
 */
export const isManaged = (d: { state: string; automaticEnabled?: boolean; backupChain: { lastFullAt?: string | null } }): boolean =>
  !!d.automaticEnabled || isReplica(d) || !!d.backupChain.lastFullAt;

export const chainLabel = (state: string): string => chainLabels[state] ?? state;

export function chainTone(state: string): Tone {
  switch (state) {
    case 'Healthy': return 'success';
    case 'NoFullBackup': return 'warning';
    default: return 'error';
  }
}

export function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '—' : d.toLocaleString('pt-BR', { dateStyle: 'short', timeStyle: 'medium' });
}

export function formatDuration(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) return '—';
  if (seconds < 60) return `${seconds.toFixed(seconds < 10 ? 1 : 0).replace('.', ',')} s`;
  const m = Math.floor(seconds / 60);
  return `${m} min ${Math.round(seconds % 60)} s`;
}

const fixes: [RegExp, string][] = [[/^AUTO_CLOSE/, 'AUTO_CLOSE OFF'], [/^AUTO_SHRINK/, 'AUTO_SHRINK OFF'], [/^PAGE_VERIFY/, 'PAGE_VERIFY CHECKSUM']];

/** O que "Corrigir opções" vai aplicar, a partir dos avisos do banco (SDD §25, D27). */
export function optionFixes(d: { optionWarnings?: string[] }): string[] {
  return (d.optionWarnings ?? []).flatMap((w) => fixes.filter(([re]) => re.test(w)).map(([, fix]) => fix));
}

export function blockingLabel(d: { blockedSessions?: number | null; longestBlockSeconds?: number | null }): string | null {
  if (!d.blockedSessions) return null;
  return `${d.blockedSessions} ${d.blockedSessions === 1 ? 'bloqueada' : 'bloqueadas'} · ${d.longestBlockSeconds ?? 0} s`;
}

export const NEW_DATABASE_NAME = /^[A-Za-z0-9_-]{1,100}$/;
const systemDatabases = ['master', 'model', 'msdb', 'tempdb'];

/** Mesma regra do BIM e do agente (D31); null quando o nome serve. */
export function newDatabaseNameError(name: string): string | null {
  const n = name.trim();
  if (!n) return 'Informe o nome.';
  if (!NEW_DATABASE_NAME.test(n)) return 'Use só letras, números, _ ou -, até 100 caracteres.';
  if (systemDatabases.includes(n.toLowerCase())) return 'Nome de banco de sistema.';
  return null;
}
