import { describe, expect, it } from 'vitest';
import { canRunAction, containerStateLabel, containerStateTone, formatBytes } from './docker';

describe('regras de ação em container (SDD §13.3, espelho da API)', () => {
  it.each([
    ['start', 'Exited', true],
    ['start', 'Created', true],
    ['start', 'Running', false],
    ['stop', 'Running', true],
    ['stop', 'Paused', true],
    ['stop', 'Exited', false],
    ['restart', 'Running', true],
    ['restart', 'Exited', true],
    ['restart', 'Dead', false],
  ] as const)('%s a partir de %s → %s', (action, state, allowed) => {
    expect(canRunAction(action, state)).toBe(allowed);
  });
});

describe('formatação de containers', () => {
  it('rótulos e tons de estado', () => {
    expect(containerStateLabel('Running')).toBe('Em execução');
    expect(containerStateLabel('Exited')).toBe('Parado');
    expect(containerStateTone('Running')).toBe('success');
    expect(containerStateTone('Exited')).toBe('error');
    expect(containerStateTone('Restarting')).toBe('warning');
  });

  it('formata memória', () => {
    expect(formatBytes(null)).toBe('—');
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(300 * 1024 * 1024)).toBe('300 MB');
    expect(formatBytes(1.5 * 1024 ** 3)).toBe('1,5 GB');
    expect(formatBytes(8.6 * 1024 ** 3)).toBe('8,6 GB');
  });
});
