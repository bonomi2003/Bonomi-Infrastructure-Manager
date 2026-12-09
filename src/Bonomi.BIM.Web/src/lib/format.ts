export type Tone = 'success' | 'warning' | 'error' | 'info';

export function formatPercent(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) return '—';
  return `${Math.round(Math.min(100, Math.max(0, value)))}%`;
}

const labels: Record<string, string> = {
  Online: 'Ativo',
  Offline: 'Offline',
  Unreachable: 'Sem comunicação',
  Pending: 'Pendente',
  Maintenance: 'Manutenção',
};

export const serverStatusLabel = (status: string): string => labels[status] ?? status;

export function serverStatusTone(status: string): Tone {
  switch (status) {
    case 'Online': return 'success';
    case 'Offline': return 'error';
    case 'Unreachable':
    case 'Maintenance': return 'warning';
    default: return 'info';
  }
}

export const serversOnlineLabel = (online: number, total: number): string => `${online}/${total}`;
