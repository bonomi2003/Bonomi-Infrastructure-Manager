import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { BackupPolicyDialog } from './BackupPolicyDialog';
import { buildTheme } from '../theme';
import type { BackupPolicy, SaveBackupPolicy } from '../api/types';

const policy: BackupPolicy = {
  databaseId: 'd1', databaseName: 'FiadoDigital', isDefault: true, fullAtUtc: '02:00', fullEnabled: true, logIntervalSeconds: 30,
  differentialIntervalHours: 6, monthlyDay: 1, monthlyAtUtc: '03:00', fullRetentionDays: 30, differentialRetentionDays: 7,
  logRetentionDays: 7, monthlyRetentionMonths: 12, retentionEnabled: false, restoreTestDay: 'Sunday', restoreTestAtUtc: '04:00',
  updatedAt: null, updatedBy: null,
};

function renderDialog(canEdit = true, save = vi.fn((_: string, body: SaveBackupPolicy) => Promise.resolve({ ...policy, ...body, isDefault: false }))) {
  const load = vi.fn((_: string) => Promise.resolve(policy));
  const onClose = vi.fn();
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <BackupPolicyDialog database={{ id: 'd1', name: 'FiadoDigital' }} load={load} save={save} canEdit={canEdit} onClose={onClose} />
    </ThemeProvider>,
  );
  return { load, save, onClose };
}

describe('BackupPolicyDialog', () => {
  it('mostra a política padrão da especificação', async () => {
    const { load } = renderDialog();
    expect(load).toHaveBeenCalledWith('d1');
    expect(await screen.findByLabelText('Intervalo do log (s)')).toHaveValue(30);
    expect(screen.getByLabelText('Completo diário às (UTC)')).toHaveValue('02:00');
    expect(screen.getByLabelText('Diferencial a cada (h)')).toHaveValue(6);
    expect(screen.getByText(/Política padrão/)).toBeInTheDocument();
  });

  it('salva os valores editados', async () => {
    const { save, onClose } = renderDialog();
    const log = await screen.findByLabelText('Intervalo do log (s)');
    await userEvent.clear(log);
    await userEvent.type(log, '60');
    await userEvent.click(screen.getByLabelText('Limpeza automática dos backups vencidos'));
    await userEvent.click(screen.getByLabelText('Backup automático pelo BIM'));
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));

    await waitFor(() => expect(save).toHaveBeenCalled());
    const [id, body] = save.mock.calls[0];
    expect(id).toBe('d1');
    expect(body.logIntervalSeconds).toBe(60);
    expect(body.retentionEnabled).toBe(true);
    expect(body.automaticEnabled).toBe(true); // opt-in por banco (SDD §30, D55)
    expect(body.restoreTestDay).toBe('Sunday');
    expect(onClose).toHaveBeenCalled();
  });

  it('mostra o erro de validação do servidor e não fecha', async () => {
    const save = vi.fn(() => Promise.reject(new Error('Intervalo do log deve ser 0 (desligado) ou entre 15 s e 1 h.')));
    const { onClose } = renderDialog(true, save);
    await screen.findByLabelText('Intervalo do log (s)');
    await userEvent.click(screen.getByRole('button', { name: 'Salvar' }));
    expect(await screen.findByText(/entre 15 s e 1 h/)).toBeInTheDocument();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('sem permissão, mostra somente leitura', async () => {
    renderDialog(false);
    expect(await screen.findByLabelText('Intervalo do log (s)')).toBeDisabled();
    expect(screen.queryByRole('button', { name: 'Salvar' })).not.toBeInTheDocument();
  });
});
