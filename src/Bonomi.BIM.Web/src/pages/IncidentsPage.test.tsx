import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { act } from 'react';
import { IncidentsPage, type IncidentsApi } from './IncidentsPage';
import { buildTheme } from '../theme';
import type { Incident } from '../api/types';
import { createFakeRealtime } from '../api/realtime';

const incident = (extra: Partial<Incident> = {}): Incident => ({
  id: 'i1', number: 12, title: 'SQL-01 com problemas', rootResource: 'server/s1', rootName: 'SQL-01', status: 'Open', severity: 'Critical',
  assignee: null, rootCause: null, autoResolved: false, openedAt: '2026-12-10T10:00:00Z', acknowledgedAt: null, resolvedAt: null,
  alerts: [
    { ruleKey: 'cpu.sustained', resource: 'server/s1', level: 'Critical', peakLevel: 'Critical', message: 'CPU 95% sustentada', raisedAt: '2026-12-10T10:00:00Z', updatedAt: '2026-12-10T10:00:00Z' },
    { ruleKey: 'agent.silence', resource: 'server/s1', level: 'Warning', peakLevel: 'Warning', message: 'Agente sem contato há 45 s', raisedAt: '2026-12-10T10:01:00Z', updatedAt: '2026-12-10T10:01:00Z' },
  ],
  timeline: [{ at: '2026-12-10T10:00:00Z', kind: 'opened', actor: 'BIM', text: 'Aberto: CPU 95% sustentada' }],
  ...extra,
});

function renderPage({ list = [incident()], canManage = true } = {}) {
  const realtime = createFakeRealtime();
  let current = list;
  const api: IncidentsApi = {
    listIncidents: vi.fn((_?: 'open' | 'resolved') => Promise.resolve(current)),
    getIncidentMetrics: vi.fn((_?: number) => Promise.resolve({ days: 30, total: 5, open: 1, meanTimeToAcknowledgeSeconds: 240, meanTimeToResolveSeconds: 3900 })),
    listActiveAlerts: vi.fn(() => Promise.resolve([
      { ruleKey: 'cpu.sustained', resource: 'server/s1', rootResource: 'server/s1', rootName: 'SQL-01', level: 'Critical', message: 'CPU 95% sustentada', since: '2026-12-10T10:00:00Z', updatedAt: '2026-12-10T10:00:00Z' },
    ])),
    getIncidentReport: vi.fn((_: string) => Promise.resolve('# INC-0012')),
    acknowledgeIncident: vi.fn((_: string) => Promise.resolve(incident({ status: 'Acknowledged' }))),
    assignIncident: vi.fn((_: string, a: string) => Promise.resolve(incident({ assignee: a }))),
    addIncidentNote: vi.fn((_: string, t: string) => Promise.resolve(incident({ timeline: [...incident().timeline, { at: '2026-12-10T10:05:00Z', kind: 'note', actor: 'ana', text: t }] }))),
    resolveIncident: vi.fn((_: string, rc: string) => Promise.resolve(incident({ status: 'Resolved', rootCause: rc }))),
  };
  const saveFile = vi.fn();
  render(
    <ThemeProvider theme={buildTheme('dark')}>
      <IncidentsPage api={api} userEmail="ana@lab.local" canManage={canManage} realtime={realtime} saveFile={saveFile} />
    </ThemeProvider>,
  );
  return { api, realtime, saveFile, setList: (l: Incident[]) => { current = l; } };
}

describe('IncidentsPage', () => {
  it('mostra métricas MTTA/MTTR, alertas ativos e a lista (RF132, RF139)', async () => {
    renderPage();
    expect(await screen.findByTestId('kpi-open')).toHaveTextContent('1');
    expect(screen.getByTestId('kpi-mtta')).toHaveTextContent('4 min');
    expect(screen.getByTestId('kpi-mttr')).toHaveTextContent('1 h 05 min');
    expect(within(screen.getByRole('table', { name: 'alertas ativos' })).getByText('SQL-01')).toBeInTheDocument();
    const row = await screen.findByTestId('incident-row');
    expect(row).toHaveTextContent('INC-0012 · SQL-01 com problemas');
    expect(row).toHaveTextContent('2 alerta(s)');
  });

  it('assume, atribui, anota e encerra com causa raiz (RF135–RF138)', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByTestId('incident-row'));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('list', { name: 'linha do tempo' })).toHaveTextContent('Aberto: CPU 95% sustentada');

    await userEvent.click(within(dialog).getByRole('button', { name: 'Assumir' }));
    expect(api.acknowledgeIncident).toHaveBeenCalledWith('i1');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Atribuir a mim' }));
    expect(api.assignIncident).toHaveBeenCalledWith('i1', 'ana@lab.local');

    await userEvent.type(within(dialog).getByLabelText('Nota'), 'Reiniciei o serviço');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Adicionar' }));
    await waitFor(() => expect(api.addIncidentNote).toHaveBeenCalledWith('i1', 'Reiniciei o serviço'));
    expect(await within(dialog).findByText('Reiniciei o serviço')).toBeInTheDocument();

    const encerrar = within(dialog).getByRole('button', { name: 'Encerrar' });
    expect(encerrar).toBeDisabled();
    await userEvent.type(within(dialog).getByLabelText('Causa raiz'), 'Disco cheio');
    await userEvent.click(encerrar);
    await waitFor(() => expect(api.resolveIncident).toHaveBeenCalledWith('i1', 'Disco cheio'));
    expect(await within(dialog).findByText('Causa raiz: Disco cheio')).toBeInTheDocument();
  });

  it('baixa o relatório em Markdown', async () => {
    const { saveFile } = renderPage();
    await userEvent.click(await screen.findByTestId('incident-row'));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Relatório' }));
    await waitFor(() => expect(saveFile).toHaveBeenCalledWith('INC-0012.md', '# INC-0012'));
  });

  it('troca o filtro e recarrega em tempo real', async () => {
    const { api, realtime, setList } = renderPage();
    await screen.findByTestId('incident-row');
    await userEvent.click(screen.getByRole('tab', { name: 'Encerrados' }));
    await waitFor(() => expect(api.listIncidents).toHaveBeenLastCalledWith('resolved'));
    setList([]);
    act(() => realtime.emit('incidentChanged', 'i1'));
    expect(await screen.findByText('Nenhum incidente neste filtro.')).toBeInTheDocument();
  });

  it('sem incidents.manage só consulta', async () => {
    renderPage({ canManage: false });
    await userEvent.click(await screen.findByTestId('incident-row'));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('button', { name: 'Assumir' })).not.toBeInTheDocument();
    expect(within(dialog).queryByLabelText('Causa raiz')).not.toBeInTheDocument();
  });
});
