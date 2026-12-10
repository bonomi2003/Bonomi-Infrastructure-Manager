import { describe, expect, it } from 'vitest';
import { blockingLabel, newDatabaseNameError, optionFixes, isManaged } from './databases';
import { chainLabel, chainTone, formatDuration } from './databases';

describe('formatação de bancos', () => {
  it('rótulos e tons da cadeia de backups', () => {
    expect(chainLabel('Healthy')).toBe('Íntegra');
    expect(chainTone('Healthy')).toBe('success');
    expect(chainTone('NoFullBackup')).toBe('warning');
    expect(chainTone('Broken')).toBe('error');
  });

  it('duração', () => {
    expect(formatDuration(1.25)).toBe('1,3 s');
    expect(formatDuration(42)).toBe('42 s');
    expect(formatDuration(125)).toBe('2 min 5 s');
  });
});

describe('opções, bloqueio e banco novo (SDD §25)', () => {
  it('correções a partir dos avisos', () => {
    expect(optionFixes({ optionWarnings: ['AUTO_CLOSE ligado', 'PAGE_VERIFY TORN_PAGE_DETECTION'] })).toEqual(['AUTO_CLOSE OFF', 'PAGE_VERIFY CHECKSUM']);
    expect(optionFixes({})).toEqual([]);
  });
  it('rótulo de bloqueio', () => {
    expect(blockingLabel({ blockedSessions: 0 })).toBeNull();
    expect(blockingLabel({ blockedSessions: 1, longestBlockSeconds: 12 })).toBe('1 bloqueada · 12 s');
    expect(blockingLabel({ blockedSessions: 3, longestBlockSeconds: 90 })).toBe('3 bloqueadas · 90 s');
  });
  it('nome do banco novo', () => {
    expect(newDatabaseNameError('Fiado_Testes-2')).toBeNull();
    expect(newDatabaseNameError('')).toBe('Informe o nome.');
    expect(newDatabaseNameError('a b')).toMatch(/letras/);
    expect(newDatabaseNameError('x]; DROP')).toMatch(/letras/);
    expect(newDatabaseNameError('TempDB')).toBe('Nome de banco de sistema.');
  });
});

describe('bancos gerenciados pelo BIM (SDD §30, D55)', () => {
  const base = { state: 'ONLINE', automaticEnabled: false, backupChain: { lastFullAt: null } };
  it('só aparecem por padrão os protegidos, os que já têm backup do BIM e as réplicas', () => {
    expect(isManaged(base)).toBe(false);
    expect(isManaged({ ...base, automaticEnabled: true })).toBe(true);
    expect(isManaged({ ...base, backupChain: { lastFullAt: '2026-12-10T20:00:00Z' } })).toBe(true);
    expect(isManaged({ ...base, state: 'RESTORING' })).toBe(true);
  });
});
