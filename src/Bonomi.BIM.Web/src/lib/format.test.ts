import { describe, expect, it } from 'vitest';
import { formatPercent, serverStatusLabel, serverStatusTone, serversOnlineLabel } from './format';

describe('formatPercent', () => {
  it('arredonda para inteiro com %', () => expect(formatPercent(18.4)).toBe('18%'));
  it('trata ausência de valor', () => expect(formatPercent(undefined)).toBe('—'));
  it('limita entre 0 e 100', () => {
    expect(formatPercent(130)).toBe('100%');
    expect(formatPercent(-4)).toBe('0%');
  });
});

describe('serverStatusLabel', () => {
  it.each([
    ['Online', 'Ativo'],
    ['Offline', 'Offline'],
    ['Unreachable', 'Sem comunicação'],
    ['Pending', 'Pendente'],
    ['Maintenance', 'Manutenção'],
  ])('%s -> %s', (status, label) => expect(serverStatusLabel(status)).toBe(label));
});

describe('serverStatusTone', () => {
  it('online é sucesso, offline é crítico, sem comunicação é alerta', () => {
    expect(serverStatusTone('Online')).toBe('success');
    expect(serverStatusTone('Offline')).toBe('error');
    expect(serverStatusTone('Unreachable')).toBe('warning');
    expect(serverStatusTone('Pending')).toBe('info');
  });
});

describe('serversOnlineLabel', () => {
  it('formata online/total como no protótipo', () => expect(serversOnlineLabel(4, 4)).toBe('4/4'));
});
