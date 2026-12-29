/** Perfis de acesso (SDD §12.2) com o que cada um faz. */
export const roles: { value: string; label: string; description: string }[] = [
  { value: 'SuperAdmin', label: 'SuperAdmin', description: 'Faz tudo, inclusive gerenciar usuários e aprovar' },
  { value: 'InfrastructureAdmin', label: 'Administrador de infraestrutura', description: 'Servidores, containers, bancos e pedidos de failover' },
  { value: 'DatabaseAdmin', label: 'Administrador de banco', description: 'Bancos, backups, sincronização e pedidos de failover' },
  { value: 'DevOps', label: 'DevOps', description: 'Containers e aplicações' },
  { value: 'Operator', label: 'Operador', description: 'Acompanha e trata incidentes' },
  { value: 'Approver', label: 'Aprovador', description: 'Aprova failover, troca e reconstrução pedidos por outra pessoa' },
  { value: 'Auditor', label: 'Auditor', description: 'Consulta a auditoria' },
  { value: 'Viewer', label: 'Leitura', description: 'Só consulta' },
];
export const roleLabel = (value: string): string => roles.find((r) => r.value === value)?.label ?? value;

export const PASSWORD_RULE = 'Ao menos 12 caracteres, com maiúscula, minúscula, número e símbolo.';
/** Mesma regra do servidor, só para liberar o botão. */
export const isStrongPassword = (p: string): boolean =>
  p.length >= 12 && /[a-z]/.test(p) && /[A-Z]/.test(p) && /[0-9]/.test(p) && /[^a-zA-Z0-9]/.test(p);
