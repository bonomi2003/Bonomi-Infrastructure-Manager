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

describe('AuditPage — checkpoint assinado (SDD §26, D37)', () => {
  const verification = (ok: boolean) => ({
    chainValid: true, checkpointsValid: ok, entries: 120, checkpoints: 5, keyId: 'ab12cd34ef56ab78', checkedAt: '2026-12-10T12:00:00Z',
    lastCheckpoint: { sequence: 118, entryHash: 'f'.repeat(64), entryAt: '2026-12-10T11:00:00Z', createdAt: '2026-12-10T11:00:05Z', keyId: 'ab12cd34ef56ab78', signature: 'x', payload: 'p' },
    problem: ok ? null : 'O registro da sequência 40 não confere com o checkpoint assinado: a cadeia foi reescrita.',
  });

  function renderWith(ok: boolean) {
    const api: AuditApi = {
      listAudit: vi.fn(() => Promise.resolve({ items: [entry(1)], chainValid: true, nextBefore: null })),
      exportAudit: vi.fn(() => Promise.resolve(new Blob([]))),
      verifyAudit: vi.fn(() => Promise.resolve(verification(ok))),
      exportCheckpoints: vi.fn(() => Promise.resolve(new Blob(['{}']))),
    };
    const saveBlob = vi.fn();
    render(<ThemeProvider theme={buildTheme('dark')}><AuditPage api={api} saveBlob={saveBlob} /></ThemeProvider>);
    return { api, saveBlob };
  }

  it('verifica a integridade com os checkpoints e baixa os checkpoints', async () => {
    const { api, saveBlob } = renderWith(true);
    await userEvent.click(await screen.findByRole('button', { name: 'Verificar integridade' }));

    const box = await screen.findByTestId('verification');
    expect(within(box).getByText(/120 registros e 5 checkpoints assinados conferidos/)).toBeInTheDocument();
    expect(within(box).getByText(/sequência 118/)).toBeInTheDocument();
    expect(within(box).getByText(/ab12cd34ef56ab78/)).toBeInTheDocument();
    expect(api.verifyAudit).toHaveBeenCalled();

    await userEvent.click(screen.getByRole('button', { name: 'Baixar checkpoints' }));
    await waitFor(() => expect(saveBlob).toHaveBeenCalledWith(expect.stringMatching(/^checkpoints-auditoria-.*\.json$/), expect.any(Blob)));
  });

  it('mostra o problema quando a cadeia foi reescrita', async () => {
    renderWith(false);
    await userEvent.click(await screen.findByRole('button', { name: 'Verificar integridade' }));
    expect(await screen.findByText(/a cadeia foi reescrita/)).toBeInTheDocument();
  });
});
