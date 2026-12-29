import { describe, expect, it } from 'vitest';
import { isStrongPassword, roleLabel } from './users';

describe('users', () => {
  it('traduz o perfil e mantém o desconhecido', () => {
    expect(roleLabel('Approver')).toBe('Aprovador');
    expect(roleLabel('Outro')).toBe('Outro');
  });
  it('confere a regra de senha', () => {
    expect(isStrongPassword('Us3r!Senha-Forte')).toBe(true);
    for (const p of ['Us3r!curta', 'us3r!senha-forte', 'US3R!SENHA-FORTE', 'User!Senha-Forte', 'Us3rSenhaForte1']) expect(isStrongPassword(p)).toBe(false);
  });
});
