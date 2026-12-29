import { describe, expect, it } from 'vitest';
import { canApprove, canExecute, failoverKindLabel, failoverStatusLabel, failoverStatusTone, fencingMethods, isOwnRequest, stepLabel } from './failover';
import type { Failover } from '../api/types';

const op = (extra: Partial<Failover> = {}): Failover => ({
  id: 'f1', kind: 'Failover', groupId: 'g1', groupName: 'G', targetServerId: 's2', targetServerName: 'SQL-02', status: 'AwaitingApproval',
  baseGeneration: 1, requestedBy: 'dba@x', requestedAt: '2026-12-10T10:00:00Z', fencingMethod: 'ProviderPowerOff', fencingEvidence: 'VM desligada',
  shippingPath: null, approvedBy: null, approvedAt: null, approvalExpiresAt: null, startedAt: null, finishedAt: null, recoveryPoint: null,
  observedRpoSeconds: null, observedRtoSeconds: null, nextStep: null, steps: [], ...extra,
});

describe('failover', () => {
  it('traduz tipos, estados e passos (SDD §16.6)', () => {
    expect(failoverKindLabel('PlannedSwitchover')).toBe('Troca planejada');
    expect(failoverKindLabel('Rebuild')).toBe('Reconstrução');
    expect(failoverStatusLabel('AwaitingApproval')).toBe('Aguardando aprovação');
    expect(failoverStatusTone('Blocked')).toBe('error');
    expect(failoverStatusTone('Succeeded')).toBe('success');
    expect(stepLabel('PromoteReplica')).toBe('Promover réplica');
    expect(stepLabel('Desconhecido')).toBe('Desconhecido');
  });

  it('só oferece métodos de fencing aceitos (D7)', () => {
    const values = fencingMethods.map((m) => m.value);
    expect(values).toContain('ProviderPowerOff');
    expect(values).not.toContain('HeartbeatLoss');
    expect(values).not.toContain('DnsChange');
  });

  it('aprovação: outra pessoa, ainda não aprovado (RF102)', () => {
    expect(canApprove(op(), 'chefe@x', true)).toBe(true);
    expect(canApprove(op(), 'dba@x', true)).toBe(false);
    expect(canApprove(op(), 'chefe@x', false)).toBe(false);
    expect(canApprove(op({ approvedBy: 'chefe@x' }), 'outro@x', true)).toBe(false);
  });

  it('operador único: aprova o próprio pedido só com o modo ligado (SDD §39)', () => {
    expect(canApprove(op(), 'dba@x', true, true)).toBe(true);
    expect(canApprove(op(), 'dba@x', false, true)).toBe(false);
    expect(isOwnRequest(op({ requestedById: 'u1' }), 'novo@x', 'u1')).toBe(true); // e-mail mudou depois do pedido
    expect(isOwnRequest(op({ requestedById: 'u1' }), 'dba@x', 'u2')).toBe(false);
  });

  it('execução: aprovado e dentro da validade de 15 minutos', () => {
    const now = new Date('2026-12-10T10:10:00Z');
    expect(canExecute(op(), now)).toBe(false);
    expect(canExecute(op({ approvedBy: 'c', approvalExpiresAt: '2026-12-10T10:15:00Z' }), now)).toBe(true);
    expect(canExecute(op({ approvedBy: 'c', approvalExpiresAt: '2026-12-10T10:05:00Z' }), now)).toBe(false);
    expect(canExecute(op({ approvedBy: 'c', approvalExpiresAt: '2026-12-10T10:15:00Z', status: 'Running' }), now)).toBe(false);
  });
});
