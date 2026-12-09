import type { DashboardSummary } from './types';

export interface ApiClientOptions {
  baseUrl: string;
  apiKey: string;
  fetchImpl?: typeof fetch;
}

export function createApiClient({ baseUrl, apiKey, fetchImpl = fetch }: ApiClientOptions) {
  async function get<T>(path: string): Promise<T> {
    const res = await fetchImpl(`${baseUrl}${path}`, { headers: { 'X-Api-Key': apiKey, Accept: 'application/json' } });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return (await res.json()) as T;
  }

  return {
    getDashboardSummary: () => get<DashboardSummary>('/api/v1/dashboard/summary'),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;
