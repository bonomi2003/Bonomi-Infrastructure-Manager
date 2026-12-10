import type {
  Backup, Container, ContainerAction, CreateSyncGroup, CurrentUser, DashboardSummary, Database, LoginResult, Operation, OperationAccepted,
  ServerSummary, SyncGroup, SyncOperation, Quorum, FailoverValidation, Failover, CreateFailover, FailoverSettings,
} from './types';

export interface ApiClientOptions {
  baseUrl: string;
  getToken: () => string | null;
  onUnauthorized?: () => void;
  fetchImpl?: typeof fetch;
}

export function createApiClient({ baseUrl, getToken, onUnauthorized, fetchImpl = fetch }: ApiClientOptions) {
  async function request<T>(method: string, path: string, body?: unknown, extraHeaders: Record<string, string> = {}): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json', ...extraHeaders };
    const token = getToken();
    if (token) headers.Authorization = `Bearer ${token}`;
    if (body !== undefined) headers['Content-Type'] = 'application/json';

    const res = await fetchImpl(`${baseUrl}${path}`, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    if (res.status === 401) onUnauthorized?.();
    if (!res.ok) {
      const problem = await res.json().catch(() => null);
      throw new Error(problem?.detail ?? problem?.title ?? `HTTP ${res.status}`);
    }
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
    listContainers: (serverId?: string) =>
      request<Container[]>('GET', `/api/v1/docker/containers${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    containerAction: (id: string, action: ContainerAction, idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/docker/containers/${encodeURIComponent(id)}/${action}`, undefined,
        { 'Idempotency-Key': idempotencyKey }),
    listDatabases: (serverId?: string) =>
      request<Database[]>('GET', `/api/v1/databases${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    listBackups: (databaseId: string) => request<Backup[]>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/backups?take=50`),
    requestBackup: (databaseId: string, type: 'Full' | 'Log', idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/backups`, { type },
        { 'Idempotency-Key': idempotencyKey }),
    listServers: async () => (await request<{ items: ServerSummary[] }>('GET', '/api/v1/servers?pageSize=200')).items,
    listSyncGroups: () => request<SyncGroup[]>('GET', '/api/v1/sync-groups'),
    listSyncOperations: (groupId: string) =>
      request<SyncOperation[]>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/operations?take=100`),
    createSyncGroup: (body: CreateSyncGroup) => request<SyncGroup>('POST', '/api/v1/sync-groups', body),
    pauseSyncGroup: (groupId: string) => request<SyncGroup>('POST', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/pause`),
    resumeSyncGroup: (groupId: string) => request<SyncGroup>('POST', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/resume`),
    saveFailoverSettings: (groupId: string, body: FailoverSettings) =>
      request<SyncGroup>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/failover-settings`, body),
    getQuorum: (groupId: string) => request<Quorum>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/quorum`),
    validateFailover: (groupId: string, targetServerId: string, planned: boolean) =>
      request<FailoverValidation>('POST', '/api/v1/failovers/validate', { groupId, targetServerId, planned }),
    requestFailover: (body: CreateFailover) => request<Failover>('POST', '/api/v1/failovers', body),
    requestRebuild: (groupId: string, serverId: string, shippingPath: string) =>
      request<Failover>('POST', '/api/v1/failbacks', { groupId, serverId, shippingPath }),
    listFailovers: (groupId?: string) =>
      request<Failover[]>('GET', `/api/v1/failovers?take=50${groupId ? `&groupId=${encodeURIComponent(groupId)}` : ''}`),
    failoverAction: (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel') =>
      request<Failover>('POST', `/api/v1/failovers/${encodeURIComponent(id)}/${action}`),
    listOperations: (serverId?: string) =>
      request<Operation[]>('GET', `/api/v1/docker/operations${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    getSharedKey: async () => (await request<{ sharedKey: string }>('POST', '/api/v1/auth/manage/2fa', {})).sharedKey,
    enableTwoFactor: (code: string) =>
      request<{ recoveryCodes: string[] }>('POST', '/api/v1/auth/manage/2fa', { enable: true, twoFactorCode: code, resetSharedKey: false }),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;
