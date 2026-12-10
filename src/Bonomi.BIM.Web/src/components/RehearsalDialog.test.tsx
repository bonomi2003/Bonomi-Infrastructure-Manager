import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { RehearsalDialog } from './RehearsalDialog';
import type { Rehearsal, SyncGroup } from '../api/types';

const group = {
  id: 'g1', name: 'LAB', primaryServerId: 's1', primaryServerName: 'SQL-01',
  members: [
    { memberId: 'm1', serverId: 's1', serverName: 'SQL-01', role: 'Primary' },
    { memberId: 'm2', serverId: 's2', serverName: 'SQL-02', role: 'Secondary' },
  ],
} as unknown as SyncGroup;

const steps = (blocked = false) => [
  { type: 'ValidateConditions', status: blocked ? 'Blocked' : 'Ok', title: 'Validar condições', explanation: blocked ? 'Hoje a operação seria recusada: a réplica do alvo não está íntegra.' : 'Réplica íntegra.' },
  { type: 'FencePrimary', status: 'Ok', title: 'Rebaixar o primário', explanation: 'O agente do primário faz o último backup de log.' },
  { type: 'ApplyRemainingLogs', status: 'Warning', title: 'Aplicar logs restantes', explanation: 'A réplica está 15 min atrás.' },
];

const rehearsal = (over: Partial<Rehearsal> = {}): Rehearsal => ({
  id: 'r1', groupId: 'g1', groupName: 'LAB', targetServerId: 's2', targetServerName: 'SQL-02', planned: true, ready: true, steps: steps(),
  estimatedRtoSeconds: 31, rtoBasis: 'mediana de 3 operações deste grupo', estimatedLossSeconds: 900, blockers: [],
  quorum: { groupId: 'g1', configured: true, reached: false, votes: 0, required: 2, voters: [] }, requestedBy: 'admin@lab.local', at: '2026-12-10T12:00:00Z',
  ...over,
});

function setup(result = rehearsal(), history: Rehearsal[] = []) {
  const api = {
    rehearseFailover: vi.fn((_g: string, _t: string, _p: boolean) => Promise.resolve(result)),
    listRehearsals: vi.fn((_g: string) => Promise.resolve(history)),
  };
  render(<RehearsalDialog group={group} api={api} onClose={vi.fn()} />);
  return api;
}

describe('RehearsalDialog (RF113, SDD §26)', () => {
  it('ensaia a troca planejada para a réplica e mostra as etapas e estimativas', async () => {
    const api = setup();
    await userEvent.click(screen.getByRole('button', { name: 'Ensaiar' }));

    await waitFor(() => expect(api.rehearseFailover).toHaveBeenCalledWith('g1', 's2', true));
    expect(await screen.findByText('Pronto: nada impede a operação agora.')).toBeInTheDocument();
    const warn = screen.getByText(/Aplicar logs restantes/).closest('li')!;
    expect(within(warn).getByText('Atenção')).toBeInTheDocument();
    const estimates = screen.getByTestId('estimates');
    expect(within(estimates).getByText('31 s')).toBeInTheDocument();
    expect(within(estimates).getByText(/mediana de 3 operações/)).toBeInTheDocument();
    expect(within(estimates).getByText('0 s')).toBeInTheDocument();
    expect(screen.getByText(/Nada foi alterado/)).toBeInTheDocument();
  });

  it('ensaia failover não planejado e mostra o bloqueio', async () => {
    const api = setup(rehearsal({ ready: false, planned: false, steps: steps(true), blockers: ['ReplicaChainBroken'] }));
    await userEvent.click(screen.getByLabelText('Failover (primário caiu)'));
    await userEvent.click(screen.getByRole('button', { name: 'Ensaiar' }));

    await waitFor(() => expect(api.rehearseFailover).toHaveBeenCalledWith('g1', 's2', false));
    expect(await screen.findByText('Bloqueado: hoje a operação seria recusada.')).toBeInTheDocument();
    const step = screen.getByText(/Validar condições/).closest('li')!;
    expect(within(step).getByText('Bloqueia')).toBeInTheDocument();
  });

  it('lista os ensaios anteriores', async () => {
    setup(rehearsal(), [rehearsal({ id: 'old', ready: false, at: '2026-12-09T08:00:00Z', requestedBy: 'dba@lab.local' })]);
    const row = (await screen.findByText('dba@lab.local')).closest('tr')!;
    expect(within(row).getByText('Bloqueado')).toBeInTheDocument();
  });
});
