import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { AlertsPage, type AlertsApi } from './AlertsPage';
import { buildTheme } from '../theme';
import type { AlertRule, NotificationChannel } from '../api/types';

const rules: AlertRule[] = [
  { key: 'cpu.sustained', name: 'CPU sustentada', warning: 75, critical: 90, consecutiveSamples: 4, lowerIsWorse: false, enabled: true },
  { key: 'ssl.expiry', name: 'Certificado SSL', warning: 30, critical: 7, consecutiveSamples: 1, lowerIsWorse: true, enabled: true },
];
const webhook: NotificationChannel = {
  kind: 'Webhook', enabled: true, settings: { url: 'https://hooks/bim' }, secretConfigured: true, lastSentAt: null, lastError: 'HTTP 500',
};

function renderPage(canManage = true) {
  const api: AlertsApi = {
    listAlertRules: vi.fn(() => Promise.resolve(rules)),
    updateAlertRule: vi.fn((_k: string, _b) => Promise.resolve(rules[0])),
    listChannels: vi.fn(() => Promise.resolve([webhook])),
    saveChannel: vi.fn((_k: string, _b) => Promise.resolve(webhook)),
    testChannel: vi.fn((_k: string) => Promise.resolve({ ok: false, error: 'Webhook respondeu HTTP 500.' })),
    listDeliveries: vi.fn(() => Promise.resolve([
      { id: 'd1', channel: 'Webhook', event: 'Opened', subject: '[BIM] INC-0001 aberto', status: 'Failed', attempts: 5, createdAt: '2026-12-10T10:00:00Z', sentAt: null, lastError: 'timeout' },
    ])),
  };
  render(<ThemeProvider theme={buildTheme('dark')}><AlertsPage api={api} canManage={canManage} /></ThemeProvider>);
  return api;
}

describe('AlertsPage', () => {
  it('edita limites de uma regra (RF125, RF126)', async () => {
    const api = renderPage();
    const warning = await screen.findByLabelText('Atenção de CPU sustentada');
    const row = warning.closest('tr')!;
    expect(within(row).getByRole('button', { name: 'Salvar' })).toBeDisabled();
    await userEvent.clear(warning);
    await userEvent.type(warning, '80');
    await userEvent.click(within(row).getByRole('button', { name: 'Salvar' }));
    await waitFor(() => expect(api.updateAlertRule).toHaveBeenCalledWith('cpu.sustained', { warning: 80, critical: 90, consecutiveSamples: 4, enabled: true }));
    expect(screen.getByText('ssl.expiry · menor é pior')).toBeInTheDocument();
  });

  it('salva canal sem reenviar o segredo e mostra o último erro (RF128–RF131)', async () => {
    const api = renderPage();
    const card = await screen.findByTestId('channel-Webhook');
    await waitFor(() => expect(within(card).getByLabelText(/URL/)).toHaveValue('https://hooks/bim'));
    expect(within(card).getByText('Configurado. Deixe em branco para manter.')).toBeInTheDocument();
    expect(within(card).getByText('Último erro: HTTP 500')).toBeInTheDocument();
    await userEvent.click(within(card).getByRole('button', { name: 'Salvar' }));
    await waitFor(() => expect(api.saveChannel).toHaveBeenCalledWith('Webhook', { enabled: true, settings: { url: 'https://hooks/bim' }, secret: null }));
  });

  it('valida campos obrigatórios ao ativar um canal', async () => {
    const api = renderPage();
    const card = await screen.findByTestId('channel-Telegram');
    await userEvent.click(within(card).getByRole('switch'));
    await userEvent.click(within(card).getByRole('button', { name: 'Salvar' }));
    expect(await within(card).findByText('Preencha: Chat ID.')).toBeInTheDocument();
    expect(api.saveChannel).not.toHaveBeenCalled();
  });

  it('configura o WhatsApp pela Evolution API (RF129, SDD §27)', async () => {
    const api = renderPage();
    const card = await screen.findByTestId('channel-WhatsApp');
    expect(within(card).getByText('WhatsApp (Evolution API)')).toBeInTheDocument();
    await userEvent.click(within(card).getByRole('switch'));
    await userEvent.type(within(card).getByLabelText(/URL da Evolution API/), 'https://evo.bonomi.com.br');
    await userEvent.type(within(card).getByLabelText(/Instância/), 'bonomi');
    await userEvent.type(within(card).getByLabelText(/Destinos/), '5511999998888');
    await userEvent.type(within(card).getByLabelText(/API key/), 'chave-evo');
    await userEvent.click(within(card).getByRole('button', { name: 'Salvar' }));
    await waitFor(() => expect(api.saveChannel).toHaveBeenCalledWith('WhatsApp', {
      enabled: true, settings: { baseUrl: 'https://evo.bonomi.com.br', instance: 'bonomi', to: '5511999998888' }, secret: 'chave-evo',
    }));
  });

  it('mostra o resultado do teste e os envios', async () => {
    const api = renderPage();
    const card = await screen.findByTestId('channel-Webhook');
    await waitFor(() => expect(within(card).getByRole('button', { name: 'Enviar teste' })).toBeEnabled());
    await userEvent.click(within(card).getByRole('button', { name: 'Enviar teste' }));
    expect(api.testChannel).toHaveBeenCalledWith('Webhook');
    expect(await screen.findByText('Webhook: Webhook respondeu HTTP 500.')).toBeInTheDocument();
    expect(within(screen.getByRole('table', { name: 'envios' })).getByText('Falhou')).toBeInTheDocument();
  });

  it('sem alerts.manage mostra só as regras, sem edição', async () => {
    const api = renderPage(false);
    expect(await screen.findByLabelText('Atenção de CPU sustentada')).toBeDisabled();
    expect(screen.queryByTestId('channel-Webhook')).not.toBeInTheDocument();
    expect(api.listChannels).not.toHaveBeenCalled();
  });
});
