import { describe, expect, it, vi } from 'vitest';
import { createApiClient } from './client';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

describe('api client', () => {
  it('envia o token bearer e lê o resumo', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ serversTotal: 1 }));
    const api = createApiClient({ baseUrl: '', getToken: () => 'tok', fetchImpl: fetchMock });

    const result = await api.getDashboardSummary();

    expect(result.serversTotal).toBe(1);
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/dashboard/summary');
    expect(new Headers(init.headers).get('Authorization')).toBe('Bearer tok');
  });

  it('avisa sessão expirada em 401', async () => {
    const onUnauthorized = vi.fn();
    const api = createApiClient({ baseUrl: '', getToken: () => 'x', fetchImpl: vi.fn().mockResolvedValue(new Response('', { status: 401 })), onUnauthorized });
    await expect(api.getDashboardSummary()).rejects.toThrow('HTTP 401');
    expect(onUnauthorized).toHaveBeenCalled();
  });

  it('login devolve o token de acesso', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ tokenType: 'Bearer', accessToken: 'abc', expiresIn: 1800, refreshToken: 'r' }));
    const api = createApiClient({ baseUrl: '', getToken: () => null, fetchImpl: fetchMock });

    const r = await api.login('a@b.c', 'senha', '123456');

    expect(r).toEqual({ status: 'ok', accessToken: 'abc' });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/auth/login');
    expect(JSON.parse(init.body)).toEqual({ email: 'a@b.c', password: 'senha', twoFactorCode: '123456' });
  });

  it('login identifica quando o segundo fator é exigido (RNF004)', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ title: 'Unauthorized', status: 401, detail: 'RequiresTwoFactor' }, 401));
    const api = createApiClient({ baseUrl: '', getToken: () => null, fetchImpl: fetchMock });
    expect(await api.login('a@b.c', 'senha')).toEqual({ status: 'requiresTwoFactor' });
  });

  it('login com credenciais erradas', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ status: 401, detail: 'Failed' }, 401));
    const api = createApiClient({ baseUrl: '', getToken: () => null, fetchImpl: fetchMock });
    expect(await api.login('a@b.c', 'x')).toEqual({ status: 'invalid' });
  });

  it('habilita o autenticador e devolve códigos de recuperação', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ sharedKey: 'K', recoveryCodes: ['r1', 'r2'], isTwoFactorEnabled: true }));
    const api = createApiClient({ baseUrl: '', getToken: () => 't', fetchImpl: fetchMock });
    const r = await api.enableTwoFactor('654321');
    expect(r.recoveryCodes).toEqual(['r1', 'r2']);
    expect(JSON.parse(fetchMock.mock.calls[0][1].body)).toEqual({ enable: true, twoFactorCode: '654321', resetSharedKey: false });
  });

  it('envia ação em container com Idempotency-Key e aceita 202 (RF039)', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ operationId: 'op', status: 'Pending', operationType: 'RestartContainer', message: 'm' }, 202));
    const api = createApiClient({ baseUrl: '', getToken: () => 't', fetchImpl: fetchMock });

    const r = await api.containerAction('c1', 'restart', 'chave-1');

    expect(r.operationId).toBe('op');
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/docker/containers/c1/restart');
    expect(init.method).toBe('POST');
    expect(new Headers(init.headers).get('Idempotency-Key')).toBe('chave-1');
  });

  it('erro da API traz o detalhe do ProblemDetails', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json({ status: 409, title: 'Conflito', detail: 'container em Running' }, 409));
    const api = createApiClient({ baseUrl: '', getToken: () => 't', fetchImpl: fetchMock });
    await expect(api.containerAction('c1', 'start', 'k')).rejects.toThrow('container em Running');
  });

  it('lista containers filtrando por servidor', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json([]));
    const api = createApiClient({ baseUrl: '', getToken: () => 't', fetchImpl: fetchMock });
    await api.listContainers('s1');
    expect(fetchMock.mock.calls[0][0]).toBe('/api/v1/docker/containers?serverId=s1');
  });
});
