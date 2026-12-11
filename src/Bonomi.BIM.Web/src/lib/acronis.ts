/** Ajudantes da página Backup externo (Acronis Cyber Protect Cloud, SDD §28). */

export type Tone = 'success' | 'warning' | 'error' | 'default';

export function ageLabel(hours: number | null): string {
  if (hours === null) return 'sem plano';
  if (hours < 1) return 'há menos de 1 h';
  if (hours < 48) return `há ${Math.floor(hours)} h`;
  return `há ${Math.floor(hours / 24)} d`;
}

/** Mesmos limites padrão da regra acronis.backup.age (D46). */
export function ageTone(hours: number | null): Tone {
  if (hours === null) return 'default';
  if (hours >= 50) return 'error';
  if (hours >= 26) return 'warning';
  return 'success';
}

export function statusInfo(status: string): { label: string; color: Tone } {
  switch (status) {
    case 'ok': return { label: 'OK', color: 'success' };
    case 'warning': return { label: 'Aviso', color: 'warning' };
    case 'error': return { label: 'Erro', color: 'error' };
    case 'critical': return { label: 'Crítico', color: 'error' };
    case 'no_policies_applied': return { label: 'Sem plano', color: 'default' };
    default: return { label: status || 'desconhecido', color: 'default' };
  }
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function internalHttp(url: URL): boolean {
  const h = url.hostname;
  if (h === 'localhost' || h === '127.0.0.1' || !h.includes('.')) return true;
  return /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(h);
}

/** Espelha a validação do servidor (D43): HTTPS, ou HTTP só para endereço interno. */
export function integrationErrors(
  f: { datacenterUrl: string; clientId: string; tenantId: string; clientSecret: string }, secretConfigured: boolean,
): string[] {
  const errors: string[] = [];
  let url: URL | null = null;
  try { url = new URL(f.datacenterUrl.trim()); } catch { url = null; }
  if (!url || !(url.protocol === 'https:' || (url.protocol === 'http:' && internalHttp(url))))
    errors.push('A URL do datacenter precisa ser HTTPS.');
  if (!f.clientId.trim()) errors.push('Informe o client id.');
  if (!f.clientSecret && !secretConfigured) errors.push('Informe o client secret.');
  if (f.tenantId.trim() && !GUID.test(f.tenantId.trim())) errors.push('O tenant é um GUID do Acronis (ou deixe em branco).');
  return errors;
}

/** Validação da conta (SDD §32): nome obrigatório, até 80 caracteres e único, mais as regras da integração. */
export function accountErrors(
  f: { name: string; datacenterUrl: string; clientId: string; tenantId: string; clientSecret: string }, secretConfigured: boolean, otherNames: string[],
): string[] {
  const errors: string[] = [];
  const name = f.name.trim();
  if (!name) errors.push('Informe o nome da conta.');
  else if (name.length > 80) errors.push('O nome tem no máximo 80 caracteres.');
  else if (otherNames.some((n) => n.trim().toLowerCase() === name.toLowerCase())) errors.push('Já existe uma conta com esse nome.');
  return [...errors, ...integrationErrors(f, secretConfigured)];
}
