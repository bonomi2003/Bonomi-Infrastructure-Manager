import type { EnvironmentInfo } from '../api/types';

/** Ambiente semeado pela migração (SDD §19.1): o mesmo id que o painel usava fixo. */
export const DEFAULT_ENVIRONMENT_ID = '00000000-0000-0000-0000-00000000001a';
export const ENVIRONMENT_KEY = 'bim.environment';

export const KIND_LABELS: Record<string, string> = {
  Production: 'Produção',
  Staging: 'Homologação',
  Development: 'Desenvolvimento',
};

export function environmentLabel(env: EnvironmentInfo | undefined): string {
  return env ? `${env.projectName} / ${env.name}` : 'Todos os ambientes';
}

/** O ambiente lembrado no navegador, senão o padrão, senão o primeiro cadastrado. */
export function pickEnvironment(list: EnvironmentInfo[], stored: string | null): string | null {
  if (stored && list.some((e) => e.id === stored)) return stored;
  if (list.some((e) => e.id === DEFAULT_ENVIRONMENT_ID)) return DEFAULT_ENVIRONMENT_ID;
  return list[0]?.id ?? null;
}
