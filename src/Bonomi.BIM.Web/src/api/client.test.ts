import { afterEach, describe, expect, it, vi } from 'vitest';
import { createApiClient } from './client';

afterEach(() => vi.restoreAllMocks());

describe('api client', () => {
  it('envia a chave administrativa e lê o resumo', async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({ serversTotal: 1 }), { status: 200 }));
    const api = createApiClient({ baseUrl: '', apiKey: 'k', fetchImpl: fetchMock });

    const result = await api.getDashboardSummary();

    expect(result.serversTotal).toBe(1);
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/dashboard/summary');
    expect(new Headers(init.headers).get('X-Api-Key')).toBe('k');
  });

  it('lança erro com o status em respostas não-2xx', async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response('', { status: 401 }));
    const api = createApiClient({ baseUrl: '', apiKey: '', fetchImpl: fetchMock });
    await expect(api.getDashboardSummary()).rejects.toThrow('HTTP 401');
  });
});
