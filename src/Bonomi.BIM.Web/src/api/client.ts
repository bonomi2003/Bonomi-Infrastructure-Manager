import type { CurrentUser, DashboardSummary, LoginResult } from './types';

export interface ApiClientOptions {
  baseUrl: string;
  getToken: () => string | null;
  onUnauthorized?: () => void;
  fetchImpl?: typeof fetch;
}

export function createApiClient({ baseUrl, getToken, onUnauthorized, fetchImpl = fetch }: ApiClientOptions) {
  async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    const token = getToken();
    if (token) headers.Authorization = `Bearer ${token}`;
    if (body !== undefined) headers['Content-Type'] = 'application/json';

    const res = await fetchImpl(`${baseUrl}${path}`, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    if (res.status === 401) onUnauthorized?.();
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return (await res.json()) as T;
  }

  return {
    async login(email: string, password: string, twoFactorCode?: string): Promise<LoginResult> {
      const body: Record<string, string> = { email, password };
      if (twoFactorCode) body.twoFactorCode = twoFactorCode;
      const res = await fetchImpl(`${baseUrl}/api/v1/auth/login`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
        body: JSON.stringify(body),
      });
      if (res.ok) return { status: 'ok', accessToken: (await res.json()).accessToken };
      const problem = await res.json().catch(() => ({}));
      return problem?.detail === 'RequiresTwoFactor' ? { status: 'requiresTwoFactor' } : { status: 'invalid' };
    },
    me: () => request<CurrentUser>('GET', '/api/v1/users/me'),
    getDashboardSummary: () => request<DashboardSummary>('GET', '/api/v1/dashboard/summary'),
    getSharedKey: async () => (await request<{ sharedKey: string }>('POST', '/api/v1/auth/manage/2fa', {})).sharedKey,
    enableTwoFactor: (code: string) =>
      request<{ recoveryCodes: string[] }>('POST', '/api/v1/auth/manage/2fa', { enable: true, twoFactorCode: code, resetSharedKey: false }),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;
