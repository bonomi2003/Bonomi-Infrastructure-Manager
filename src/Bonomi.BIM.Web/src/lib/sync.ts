import type { Tone } from './format';

const stateLabels: Record<string, string> = {
  NotConfigured: 'Não configurada',
  Initializing: 'Inicializando',
  Synchronizing: 'Sincronizando',
  Healthy: 'Saudável',
  Delayed: 'Atrasada',
  Critical: 'Crítica',
  Paused: 'Pausada',
  Disconnected: 'Desconectada',
  FailoverInProgress: 'Failover em andamento',
  Rebuilding: 'Reconstruindo',
  Failed: 'Falhou',
};

export const syncStateLabel = (state: string): string => stateLabels[state] ?? state;

export function syncStateTone(state: string): Tone {
  switch (state) {
    case 'Healthy': return 'success';
    case 'Synchronizing':
    case 'Initializing': return 'info';
    case 'Delayed':
    case 'Paused':
    case 'FailoverInProgress':
    case 'Rebuilding': return 'warning';
    default: return 'error';
  }
}

export function formatLag(seconds: number | null | undefined): string {
  if (seconds == null || !Number.isFinite(seconds)) return '—';
  if (seconds < 60) return `${Math.round(seconds)} s`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)} min ${Math.round(seconds % 60)} s`;
  return `${Math.floor(seconds / 3600)} h ${Math.floor((seconds % 3600) / 60)} min`;
}

const blockLabels: Record<string, string> = {
  MissingLog: 'Cadeia bloqueada: log ausente entre os arquivos recebidos',
  RecoveryForkMismatch: 'Cadeia bloqueada: recovery fork divergente',
  DatabaseOnline: 'O banco já existe ONLINE no secundário; a réplica não sobrescreve',
  NoFullBackup: 'Aguardando o backup completo inicial',
};

export const blockReasonLabel = (reason: string | null | undefined): string => (reason ? blockLabels[reason] ?? reason : '');

const operationLabels: Record<string, string> = {
  Initialize: 'Inicialização (completo)',
  Restore: 'Restauração do log',
  Rejected: 'Arquivo rejeitado',
};

export const operationLabel = (type: string): string => operationLabels[type] ?? type;
