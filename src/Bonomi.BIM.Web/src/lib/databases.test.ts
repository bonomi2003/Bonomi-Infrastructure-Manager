import { describe, expect, it } from 'vitest';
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
