import { describe, expect, it } from 'vitest';
import {
  auditQuery, certificateDaysLeft, formatAvailability, formatDuration, healthLabel, healthTone, incidentLabel, levelTone, missingChannelFields,
} from './monitoring';

describe('monitoring helpers', () => {
  it('traduz e colore o estado de saúde', () => {
    expect(healthLabel('Down')).toBe('Fora do ar');
    expect(healthTone('Down')).toBe('error');
    expect(healthTone('Degraded')).toBe('warning');
    expect(healthTone('Healthy')).toBe('success');
    expect(healthTone('Unknown')).toBe('info');
  });

  it('formata durações curtas', () => {
    expect(formatDuration(null)).toBe('—');
    expect(formatDuration(42)).toBe('42 s');
    expect(formatDuration(180)).toBe('3 min');
    expect(formatDuration(3900)).toBe('1 h 05 min');
    expect(formatDuration(7200)).toBe('2 h');
    expect(formatDuration(2 * 86_400 + 3 * 3600)).toBe('2 d 3 h');
  });

  it('formata disponibilidade com vírgula', () => {
    expect(formatAvailability(null)).toBe('—');
    expect(formatAvailability(100)).toBe('100%');
    expect(formatAvailability(99.987)).toBe('99,99%');
    expect(formatAvailability(87.5)).toBe('87,50%');
  });

  it('numera incidentes e colore níveis', () => {
    expect(incidentLabel(7)).toBe('INC-0007');
    expect(levelTone('Critical')).toBe('error');
    expect(levelTone('Warning')).toBe('warning');
  });

  it('conta dias até o certificado expirar', () => {
    const now = new Date('2026-12-10T00:00:00Z');
    expect(certificateDaysLeft(null, now)).toBeNull();
    expect(certificateDaysLeft('2026-12-20T12:00:00Z', now)).toBe(10);
    expect(certificateDaysLeft('2026-12-09T00:00:00Z', now)).toBe(-1);
  });

  it('valida campos obrigatórios do canal', () => {
    expect(missingChannelFields('Webhook', {})).toEqual(['URL (https)']);
    expect(missingChannelFields('Email', { host: 'smtp', port: '587', from: 'a@b', to: 'c@d' })).toEqual([]);
  });

  it('monta a query da auditoria sem campos vazios', () => {
    expect(auditQuery({})).toBe('');
    expect(auditQuery({ actor: ' ana ', action: '', before: 10, take: 50 })).toBe('?actor=ana&before=10&take=50');
  });
});
