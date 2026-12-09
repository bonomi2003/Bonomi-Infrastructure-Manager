import { describe, expect, it } from 'vitest';
import { blockReasonLabel, formatLag, operationLabel, syncStateLabel, syncStateTone } from './sync';

describe('estados da sincronização (seção 7.4)', () => {
  it.each([
    ['Healthy', 'Saudável', 'success'],
    ['Synchronizing', 'Sincronizando', 'info'],
    ['Initializing', 'Inicializando', 'info'],
    ['Delayed', 'Atrasada', 'warning'],
    ['Paused', 'Pausada', 'warning'],
    ['Critical', 'Crítica', 'error'],
    ['Disconnected', 'Desconectada', 'error'],
    ['Failed', 'Falhou', 'error'],
  ])('%s → %s (%s)', (state, label, tone) => {
    expect(syncStateLabel(state)).toBe(label);
    expect(syncStateTone(state)).toBe(tone);
  });

  it('estado desconhecido aparece como veio', () => expect(syncStateLabel('Outro')).toBe('Outro'));
});

describe('atraso (RF089)', () => {
  it.each([
    [null, '—'],
    [0, '0 s'],
    [12, '12 s'],
    [125, '2 min 5 s'],
    [3725, '1 h 2 min'],
  ])('%s → %s', (seconds, text) => expect(formatLag(seconds)).toBe(text));
});

describe('textos', () => {
  it('motivos de bloqueio', () => {
    expect(blockReasonLabel('MissingLog')).toMatch(/log ausente/i);
    expect(blockReasonLabel('DatabaseOnline')).toMatch(/ONLINE/);
    expect(blockReasonLabel('NoFullBackup')).toMatch(/backup completo/i);
    expect(blockReasonLabel(null)).toBe('');
  });

  it('operações do histórico', () => {
    expect(operationLabel('Initialize')).toBe('Inicialização (completo)');
    expect(operationLabel('Restore')).toBe('Restauração do log');
    expect(operationLabel('Rejected')).toBe('Arquivo rejeitado');
  });
});
