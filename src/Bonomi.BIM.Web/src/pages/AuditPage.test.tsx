import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { AuditPage, type AuditApi } from './AuditPage';
import { buildTheme } from '../theme';
import type { AuditEntry } from '../api/types';

const entry = (sequence: number, extra: Partial<AuditEntry> = {}): AuditEntry => ({
  sequence, at: '2026-12-10T10:00:00Z', actor: 'ana@lab.local', origin: '10.0.0.5', action: 'incident.resolve', target: 'incident/i1',
  result: 'Success', details: 'Disco cheio', ...extra,
});

function renderPage({ chainValid = true } = {}) {
  const api: AuditApi = {
    listAudit: vi.fn((f) => Promise.resolve(f.before
      ? { items: [entry(1)], chainValid, nextBefore: null }
      : { items: [entry(3), entry(2, { result: 'Failure', action: 'auth.login' })], chainValid, nextBefore: 2 })),
    exportAudit: vi.fn((_f) => Promise.resolve(new Blob(['sequence\n']))),
  };
  const saveBlob = vi.fn();
  render(<ThemeProvider theme={buildTheme('dark')}><AuditPage api={api} saveBlob={saveBlob} /></ThemeProvider>);
  return { api, saveBlob };
}

describe('AuditPage', () => {
  it('lista registros, mostra a integridade da cadeia e pagina (US006)', async () => {
    const { api } = renderPage();
    const table = await screen.findByRole('table', { name: 'auditoria' });
    expect(await within(table).findByText('incident.resolve')).toBeInTheDocument();
    expect(within(table).getByText('Failure')).toBeInTheDocument();
    expect(screen.getByTestId('chain')).toHaveTextContent('Cadeia íntegra');
    await userEvent.click(screen.getByRole('button', { name: 'Carregar mais' }));
    await waitFor(() => expect(api.listAudit).toHaveBeenLastCalledWith(expect.objectContaining({ before: 2, take: 100 })));
    expect(await within(table).findByText('1')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Carregar mais' })).not.toBeInTheDocument();
  });

  it('aplica filtros e exporta CSV com os mesmos filtros', async () => {
    const { api, saveBlob } = renderPage();
    await screen.findByRole('table', { name: 'auditoria' });
    await userEvent.type(screen.getByLabelText('Usuário'), 'ana');
    await userEvent.type(screen.getByLabelText('Ação (prefixo)'), 'incident.');
    await userEvent.click(screen.getByRole('button', { name: 'Filtrar' }));
    await waitFor(() => expect(api.listAudit).toHaveBeenLastCalledWith(expect.objectContaining({ actor: 'ana', action: 'incident.', take: 100 })));
    await userEvent.click(screen.getByRole('button', { name: 'Exportar CSV' }));
    await waitFor(() => expect(saveBlob).toHaveBeenCalled());
    expect(api.exportAudit).toHaveBeenCalledWith(expect.objectContaining({ actor: 'ana', action: 'incident.' }));
    expect(saveBlob.mock.calls[0][0]).toMatch(/^auditoria-\d{4}-\d{2}-\d{2}\.csv$/);
  });

  it('alerta quando a cadeia foi violada', async () => {
    renderPage({ chainValid: false });
    expect(await screen.findByTestId('chain')).toHaveTextContent('Cadeia violada');
  });
});
