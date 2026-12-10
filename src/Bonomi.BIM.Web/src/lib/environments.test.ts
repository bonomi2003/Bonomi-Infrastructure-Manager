import { describe, expect, it } from 'vitest';
import { DEFAULT_ENVIRONMENT_ID, environmentLabel, pickEnvironment, KIND_LABELS } from './environments';
import type { EnvironmentInfo } from '../api/types';

const env = (id: string, projectName: string, name: string, kind = 'Production'): EnvironmentInfo =>
  ({ id, projectId: 'p', projectName, name, kind, description: null, servers: 0, applications: 0 });

describe('environments', () => {
  it('rótulo "Projeto / Ambiente"', () => {
    expect(environmentLabel(env('1', 'Fiado Digital', 'Produção'))).toBe('Fiado Digital / Produção');
    expect(environmentLabel(undefined)).toBe('Todos os ambientes');
  });

  it('escolhe o salvo, senão o padrão, senão o primeiro', () => {
    const list = [env('a', 'Loja', 'Dev'), env(DEFAULT_ENVIRONMENT_ID, 'Fiado Digital', 'Produção'), env('c', 'Loja', 'Prod')];
    expect(pickEnvironment(list, 'c')).toBe('c');
    expect(pickEnvironment(list, 'sumiu')).toBe(DEFAULT_ENVIRONMENT_ID);
    expect(pickEnvironment([list[0]], null)).toBe('a');
    expect(pickEnvironment([], 'x')).toBeNull();
  });

  it('tipos em português', () => {
    expect(KIND_LABELS.Production).toBe('Produção');
    expect(KIND_LABELS.Staging).toBe('Homologação');
    expect(KIND_LABELS.Development).toBe('Desenvolvimento');
  });
});
