import type { Failover } from '../api/types';
import type { Tone } from './format';

const kinds: Record<string, string> = {
  Failover: 'Failover não planejado',
  PlannedSwitchover: 'Troca planejada',
  Rebuild: 'Reconstrução',
};
export const failoverKindLabel = (kind: string): string => kinds[kind] ?? kind;

const statuses: Record<string, string> = {
  AwaitingApproval: 'Aguardando aprovação',
  Running: 'Executando',
  Blocked: 'Bloqueado',
  Succeeded: 'Concluído',
  Cancelled: 'Cancelado',
};
export const failoverStatusLabel = (status: string): string => statuses[status] ?? status;

export function failoverStatusTone(status: string): Tone {
  switch (status) {
    case 'Succeeded': return 'success';
    case 'Running': return 'info';
    case 'AwaitingApproval':
    case 'Cancelled': return 'warning';
    default: return 'error';
  }
}

const steps: Record<string, string> = {
  ValidateConditions: 'Validar condições',
  FencePrimary: 'Isolar o primário (fencing)',
  ApplyRemainingLogs: 'Aplicar logs restantes',
  PromoteReplica: 'Promover réplica',
  UpdateRouting: 'Atualizar roteamento',
  ValidateApplication: 'Validar o novo primário',
  RecordResult: 'Registrar resultado',
  PreserveFormerPrimary: 'Preservar e remover o antigo primário',
  ReinitializeReplica: 'Reinicializar a réplica',
  ValidateSynchronization: 'Validar sincronização',
};
export const stepLabel = (type: string): string => steps[type] ?? type;

const stepStatuses: Record<string, string> = { Pending: 'Pendente', Completed: 'Concluído', Failed: 'Falhou' };
export const stepStatusLabel = (status: string): string => stepStatuses[status] ?? status;

/** Métodos de fencing aceitos no failover não planejado (D7). Perda de heartbeat ou troca de DNS não isolam o primário. */
export const fencingMethods: { value: string; label: string }[] = [
  { value: 'ProviderPowerOff', label: 'Servidor desligado no provedor' },
  { value: 'NetworkIsolationVerified', label: 'Isolamento de rede verificado' },
  { value: 'SqlServiceStoppedAndFirewalled', label: 'Serviço SQL parado e porta bloqueada' },
];

export const fencingMethodLabel = (value: string | null): string =>
  value === 'TailLogBackupNoRecovery' ? 'Tail-log com NORECOVERY'
    : value === 'LeaseSelfFence' ? 'Auto-isolamento do primário (arrendamento)' : fencingMethods.find((m) => m.value === value)?.label ?? value ?? '—';

/** Pedido da própria pessoa. Compara o id; o e-mail só serve para pedidos sem id. */
export const isOwnRequest = (op: Failover, userEmail: string, userId?: string): boolean =>
  op.requestedById && userId ? op.requestedById === userId : op.requestedBy.toLowerCase() === userEmail.toLowerCase();

/** Aprovação por outra pessoa (RF102) ou pela própria no modo operador único (SDD §39); o servidor também confere. */
export const canApprove = (op: Failover, userEmail: string, hasPermission: boolean, singleOperator = false, userId?: string): boolean =>
  hasPermission && op.status === 'AwaitingApproval' && !op.approvedBy && (singleOperator || !isOwnRequest(op, userEmail, userId));

/** Executar: aprovado e dentro dos 15 minutos de validade da aprovação. */
export const canExecute = (op: Failover, now: Date = new Date()): boolean =>
  op.status === 'AwaitingApproval' && !!op.approvedBy && !!op.approvalExpiresAt && new Date(op.approvalExpiresAt) > now;
