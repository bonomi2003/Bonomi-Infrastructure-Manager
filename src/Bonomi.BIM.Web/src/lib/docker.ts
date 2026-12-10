import type { ContainerAction } from '../api/types';
import type { Tone } from './format';

/** Mesmas regras da API (SDD §13.3); a API continua sendo a autoridade. */
const allowed: Record<ContainerAction, string[]> = {
  start: ['Created', 'Exited'],
  stop: ['Running', 'Paused', 'Restarting'],
  restart: ['Running', 'Paused', 'Exited', 'Created'],
  remove: ['Exited', 'Created', 'Dead'],
};

export const canRunAction = (action: ContainerAction, state: string): boolean => allowed[action].includes(state);

const stateLabels: Record<string, string> = {
  Running: 'Em execução',
  Exited: 'Parado',
  Created: 'Criado',
  Paused: 'Pausado',
  Restarting: 'Reiniciando',
  Dead: 'Com falha',
  Removing: 'Removendo',
  Unknown: 'Desconhecido',
};

export const containerStateLabel = (state: string): string => stateLabels[state] ?? state;

export function containerStateTone(state: string): Tone {
  switch (state) {
    case 'Running': return 'success';
    case 'Exited':
    case 'Dead': return 'error';
    case 'Paused':
    case 'Restarting':
    case 'Removing': return 'warning';
    default: return 'info';
  }
}

export const actionLabels: Record<ContainerAction, string> = { start: 'Iniciar', stop: 'Parar', restart: 'Reiniciar', remove: 'Remover' };

export function formatBytes(value: number | null | undefined): string {
  if (value === null || value === undefined) return '—';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = value;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  const text = i === 0 || v >= 10 ? Math.round(v).toString() : v.toFixed(1).replace('.', ',');
  return `${text} ${units[i]}`;
}
