import { describe, expect, it } from 'vitest';
import { accountErrors, ageLabel, ageTone, integrationErrors, statusInfo } from './acronis';

describe('acronis (SDD §28)', () => {
  it('idade do último backup em horas ou dias', () => {
    expect(ageLabel(null)).toBe('sem plano');
    expect(ageLabel(0.4)).toBe('há menos de 1 h');
    expect(ageLabel(5.2)).toBe('há 5 h');
    expect(ageLabel(49)).toBe('há 2 d');
  });

  it('cor da idade segue a regra padrão (26 h alerta, 50 h crítico)', () => {
    expect(ageTone(null)).toBe('default');
    expect(ageTone(10)).toBe('success');
    expect(ageTone(27)).toBe('warning');
    expect(ageTone(51)).toBe('error');
  });

  it('estado do Acronis em português', () => {
    expect(statusInfo('ok')).toEqual({ label: 'OK', color: 'success' });
    expect(statusInfo('warning')).toEqual({ label: 'Aviso', color: 'warning' });
    expect(statusInfo('error')).toEqual({ label: 'Erro', color: 'error' });
    expect(statusInfo('critical')).toEqual({ label: 'Crítico', color: 'error' });
    expect(statusInfo('no_policies_applied')).toEqual({ label: 'Sem plano', color: 'default' });
    expect(statusInfo('outro')).toEqual({ label: 'outro', color: 'default' });
  });

  it('valida a configuração antes de enviar', () => {
    const ok = { datacenterUrl: 'https://br01-cloud.acronis.com', clientId: 'abc', tenantId: '', clientSecret: 's' };
    expect(integrationErrors(ok, false)).toEqual([]);
    expect(integrationErrors({ ...ok, datacenterUrl: 'http://br01-cloud.acronis.com' }, false)).toContain('A URL do datacenter precisa ser HTTPS.');
    expect(integrationErrors({ ...ok, clientId: ' ' }, false)).toContain('Informe o client id.');
    expect(integrationErrors({ ...ok, clientSecret: '' }, false)).toContain('Informe o client secret.');
    expect(integrationErrors({ ...ok, clientSecret: '' }, true)).toEqual([]);
    expect(integrationErrors({ ...ok, tenantId: 'x' }, false)).toContain('O tenant é um GUID do Acronis (ou deixe em branco).');
    expect(integrationErrors({ ...ok, datacenterUrl: 'http://localhost:9000' }, false)).toEqual([]);
  });

  it('conta precisa de nome único (SDD §32)', () => {
    const ok = { name: 'Cliente X', datacenterUrl: 'https://br01-cloud.acronis.com', clientId: 'abc', tenantId: '', clientSecret: 's' };
    expect(accountErrors(ok, false, ['Bonomi'])).toEqual([]);
    expect(accountErrors({ ...ok, name: ' ' }, false, [])).toContain('Informe o nome da conta.');
    expect(accountErrors({ ...ok, name: 'a'.repeat(81) }, false, [])).toContain('O nome tem no máximo 80 caracteres.');
    expect(accountErrors({ ...ok, name: 'bonomi ' }, false, ['Bonomi'])).toContain('Já existe uma conta com esse nome.');
    expect(accountErrors({ ...ok, clientSecret: '' }, false, [])).toContain('Informe o client secret.');
  });
});
