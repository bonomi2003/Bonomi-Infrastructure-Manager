import type { Tone } from './format';

const chainLabels: Record<string, string> = {
  Healthy: 'Íntegra',
  Broken: 'Quebrada',
  ForkMismatch: 'Fork divergente',
  NoFullBackup: 'Sem backup completo',
};

/** Banco de réplica (log shipping): fica em RESTORING e não tem cadeia de backups própria. */
export const isReplica = (d: { state: string }): boolean => d.state.toUpperCase() === 'RESTORING';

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
