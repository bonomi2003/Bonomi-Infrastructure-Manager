import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { SqlDiagnosticsDialog } from './SqlDiagnosticsDialog';
import type { Operation, OperationAccepted } from '../api/types';

const accepted = (id: string): OperationAccepted => ({ operationId: id, status: 'Pending', operationType: 'SqlDiagnostics', message: 'ok' });
const op = (id: string, result: object | null, status = 'Succeeded', error: string | null = null): Operation =>
  ({ id, operationType: 'SqlDiagnostics', status, createdAt: '2026-12-10T10:00:00Z', result: result ? JSON.stringify(result) : null, error });

const queries = { kind: 'queries', orderBy: 'cpu', queries: [
  { text: 'SELECT * FROM Vendas /* pesada */', database: 'FiadoDigital', executions: 12, totalCpuMs: 9000, totalDurationMs: 12000,
    totalLogicalReads: 500000, avgCpuMs: 750, avgDurationMs: 1000, avgLogicalReads: 41666.67, lastExecution: '2026-12-10T09:59:00Z' },
] };
const blocking = { kind: 'blocking', sessions: [
  { sessionId: 53, blockedBy: 0, isHeadBlocker: true, login: 'app', host: 'WEB01', program: 'Fiado', database: 'FiadoDigital',
    waitType: null, waitSeconds: 0, status: 'sleeping', text: 'BEGIN TRAN; UPDATE Conta' },
  { sessionId: 54, blockedBy: 53, isHeadBlocker: false, login: 'app', host: 'WEB02', program: 'Fiado', database: 'FiadoDigital',
    waitType: 'LCK_M_X', waitSeconds: 42, status: 'suspended', text: 'UPDATE Conta SET Saldo = 0' },
] };
const deadlocks = { kind: 'deadlocks', deadlocks: [
  { at: '2026-12-10T09:30:00Z', processes: [
    { id: 'p1', victim: true, database: 'FiadoDigital', login: 'app', host: 'WEB01', text: 'UPDATE B' },
    { id: 'p2', victim: false, database: 'FiadoDigital', login: 'app', host: 'WEB02', text: 'UPDATE A' },
  ] },
] };

function setup(results: Record<string, object>, fail = false) {
  const diagnose = vi.fn((_s: string, kind: string, _o?: string) => Promise.resolve(accepted(kind)));
  const getOperation = vi.fn((id: string) => Promise.resolve(fail ? op(id, null, 'Failed', 'SQL Server: sem VIEW SERVER STATE') : op(id, results[id])));
  const onClose = vi.fn();
  render(<SqlDiagnosticsDialog serverId="s1" serverName="SQL-01" api={{ diagnose, getOperation }} onClose={onClose} pollMs={1} />);
  return { diagnose, getOperation, onClose };
}

describe('SqlDiagnosticsDialog (SDD §25.4)', () => {
  it('abre nas consultas pesadas por CPU e troca a ordenação', async () => {
    const { diagnose } = setup({ queries });
    const row = (await screen.findByText(/SELECT \* FROM Vendas/)).closest('tr')!;
    expect(within(row).getByText('FiadoDigital')).toBeInTheDocument();
    expect(within(row).getByText('12')).toBeInTheDocument();
    expect(diagnose).toHaveBeenCalledWith('s1', 'queries', 'cpu');

    await userEvent.click(screen.getByRole('button', { name: 'Leituras' }));
    await waitFor(() => expect(diagnose).toHaveBeenLastCalledWith('s1', 'queries', 'reads'));
  });

  it('mostra a cadeia de bloqueio com a sessão raiz', async () => {
    const { diagnose } = setup({ queries, blocking });
    await screen.findByText(/SELECT \* FROM Vendas/);
    await userEvent.click(screen.getByRole('tab', { name: 'Bloqueios' }));

    const victim = (await screen.findByText('UPDATE Conta SET Saldo = 0')).closest('tr')!;
    expect(within(victim).getByText('LCK_M_X')).toBeInTheDocument();
    expect(within(victim).getByText('42 s')).toBeInTheDocument();
    const head = screen.getByText('BEGIN TRAN; UPDATE Conta').closest('tr')!;
    expect(within(head).getByText('Raiz')).toBeInTheDocument();
    expect(diagnose).toHaveBeenLastCalledWith('s1', 'blocking', undefined);
  });

  it('lista deadlocks com a vítima', async () => {
    setup({ queries, deadlocks });
    await screen.findByText(/SELECT \* FROM Vendas/);
    await userEvent.click(screen.getByRole('tab', { name: 'Deadlocks' }));

    const victim = (await screen.findByText('UPDATE B')).closest('tr')!;
    expect(within(victim).getByText('Vítima')).toBeInTheDocument();
    expect(screen.getByText('UPDATE A')).toBeInTheDocument();
  });

  it('mostra vazio e o erro do agente', async () => {
    setup({ queries: { kind: 'queries', orderBy: 'cpu', queries: [] } });
    expect(await screen.findByText('Nenhuma consulta no cache do plano.')).toBeInTheDocument();
  });

  it('mostra o erro quando o agente falha', async () => {
    setup({}, true);
    expect(await screen.findByText(/sem VIEW SERVER STATE/)).toBeInTheDocument();
  });
});
