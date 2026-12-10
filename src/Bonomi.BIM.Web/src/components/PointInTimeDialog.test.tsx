import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { PointInTimeDialog, toLocalInput } from './PointInTimeDialog';
import { buildTheme } from '../theme';
import type { PointInTimePlan, PointInTimeRequest, PointInTimeRestore } from '../api/types';

const plan: PointInTimePlan = {
  pointInTime: '2026-12-10T09:15:00Z', targetDatabase: 'FiadoDigital_pit_20261210_0915', usesStopAt: true, totalBytes: 3 * 1024 ** 2,
  files: [
    { fileName: 'FiadoDigital_FULL.bak', type: 'Full', finishedAt: '2026-12-10T02:00:05Z', sizeBytes: 2 * 1024 ** 2 },
    { fileName: 'FiadoDigital_LOG.trn', type: 'TransactionLog', finishedAt: '2026-12-10T09:15:20Z', sizeBytes: 1024 ** 2 },
  ],
};
const history: PointInTimeRestore[] = [{
  id: 'p1', status: 'Succeeded', requestedBy: 'dba@lab', requestedAt: '2026-12-10T09:20:00Z', finishedAt: '2026-12-10T09:21:00Z',
  pointInTime: '2026-12-10T08:00:00Z', targetDatabase: 'FiadoDigital_ontem', filesRestored: 4, checkDb: 'OK', rows: 1234, durationMs: 42000, error: null,
}];

function renderDialog(canRestore = true) {
  const api = {
    getRecoveryWindow: vi.fn((_: string) => Promise.resolve({ earliest: '2026-12-01T02:00:05Z', latest: '2026-12-10T09:30:00Z' })),
    previewPointInTime: vi.fn((_: string, _b: PointInTimeRequest) => Promise.resolve(plan)),
    requestPointInTime: vi.fn((_: string, _b: PointInTimeRequest, _k: string) =>
      Promise.resolve({ operationId: 'op', status: 'Pending', operationType: 'PointInTimeRestore', message: 'ok' })),
    listPointInTimeRestores: vi.fn((_: string) => Promise.resolve(history)),
  };
  const onNotice = vi.fn();
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <PointInTimeDialog database={{ id: 'd1', name: 'FiadoDigital' }} api={api} canRestore={canRestore} onClose={vi.fn()} onNotice={onNotice} />
    </ThemeProvider>,
  );
  return { api, onNotice };
}

describe('PointInTimeDialog', () => {
  it('mostra a janela recuperável e o histórico', async () => {
    renderDialog();
    expect(await screen.findByText(/Recuperável de/)).toBeInTheDocument();
    const table = await screen.findByRole('table', { name: 'restaurações' });
    expect(within(table).getByText('FiadoDigital_ontem')).toBeInTheDocument();
    expect(within(table).getByText('Concluída')).toBeInTheDocument();
  });

  it('pré-visualiza o plano e restaura depois da confirmação', async () => {
    const { api, onNotice } = renderDialog();
    const when = await screen.findByLabelText('Data e hora');
    await userEvent.clear(when);
    await userEvent.type(when, toLocalInput('2026-12-10T09:15:00Z'));
    await userEvent.click(screen.getByRole('button', { name: 'Pré-visualizar' }));

    expect(await screen.findByText('FiadoDigital_LOG.trn')).toBeInTheDocument();
    expect(screen.getByText(/FiadoDigital_pit_20261210_0915/)).toBeInTheDocument();
    expect(api.previewPointInTime.mock.calls[0][1].pointInTime).toBe('2026-12-10T09:15:00.000Z');

    await userEvent.click(screen.getByRole('button', { name: 'Restaurar em banco novo' }));
    await waitFor(() => expect(api.requestPointInTime).toHaveBeenCalled());
    expect(api.requestPointInTime.mock.calls[0][1].targetDatabase).toBe('FiadoDigital_pit_20261210_0915');
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('FiadoDigital_pit_20261210_0915'), 'info');
  });

  it('mostra o motivo quando o ponto não é recuperável', async () => {
    const { api } = renderDialog();
    api.previewPointInTime.mockRejectedValueOnce(new Error('O ponto mais recente recuperável é 10/12/2026 09:30:00 UTC.'));
    await screen.findByLabelText('Data e hora');
    await userEvent.click(screen.getByRole('button', { name: 'Pré-visualizar' }));
    expect(await screen.findByText(/mais recente recuperável/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Restaurar em banco novo' })).not.toBeInTheDocument();
  });

  it('sem permissão mostra só a janela e o histórico', async () => {
    renderDialog(false);
    expect(await screen.findByText(/Recuperável de/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Pré-visualizar' })).not.toBeInTheDocument();
  });
});
