import type {
  AutomaticFailover, AutomaticFailoverSettings, SqlRouting, UserAccount, CreateUser,
  ApplicationSettings, AuditVerification, Rehearsal, Backup, Container, ContainerAction, ContainerSettings, DockerStack, CreateDatabase, DiagnosticsKind, QueryOrder, CreateSyncGroup, CurrentUser, DashboardSummary, Database, LoginResult, Operation, OperationAccepted,
  ServerSummary, SyncGroup, SyncOperation, SyncSecondary, Quorum, FailoverValidation, Failover, CreateFailover, FailoverSettings,
  MonitoredApplication, SaveApplication, HealthCheck, Outage, Availability, AlertRule, AlertStateItem, Incident, IncidentMetrics,
  NotificationChannel, SaveChannel, AcronisIntegration, SaveAcronisIntegration, AcronisSyncResult, AcronisWorkload, AcronisAccount, SaveAcronisAccount, NotificationDelivery, AuditFilter, AuditPage, RestoreTest, BackupPolicy, SaveBackupPolicy, PointInTimeRequest, RecoveryWindow, PointInTimePlan, PointInTimeRestore, ServerDetail, CreateServer, RegisterServerResult, MetricSample,
  EnvironmentInfo, ProjectInfo, SaveProject, SaveEnvironment,
} from './types';
import { auditQuery } from '../lib/monitoring';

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
    if (res.status === 204) return undefined as T;
    return (await res.json()) as T;
  }

  async function download(path: string): Promise<Blob> {
    const headers: Record<string, string> = {};
    const token = getToken();
    if (token) headers.Authorization = `Bearer ${token}`;
    const res = await fetchImpl(`${baseUrl}${path}`, { method: 'GET', headers });
    if (res.status === 401) onUnauthorized?.();
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return res.blob();
  }

  async function text(path: string): Promise<string> {
    return (await download(path)).text();
  }

  const id = encodeURIComponent;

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
    // ---- Usuários e "Meus dados" (SDD §40) ----
    listUsers: () => request<UserAccount[]>('GET', '/api/v1/users'),
    createUser: (body: CreateUser) => request<UserAccount>('POST', '/api/v1/users', body),
    updateUser: (userId: string, body: { displayName: string | null; roles: string[] }) => request<UserAccount>('PUT', `/api/v1/users/${id(userId)}`, body),
    setUserDisabled: (userId: string, disabled: boolean) => request<void>('POST', `/api/v1/users/${id(userId)}/${disabled ? 'disable' : 'enable'}`),
    resetUserPassword: (userId: string, newPassword: string) => request<void>('POST', `/api/v1/users/${id(userId)}/password`, { newPassword }),
    resetUserMfa: (userId: string) => request<void>('POST', `/api/v1/users/${id(userId)}/mfa/reset`),
    updateMyName: (displayName: string | null) => request<void>('PUT', '/api/v1/users/me', { displayName }),
    changeMyEmail: (newEmail: string, currentPassword: string) => request<void>('POST', '/api/v1/users/me/email', { newEmail, currentPassword }),
    changeMyPassword: (currentPassword: string, newPassword: string) => request<void>('POST', '/api/v1/users/me/password', { currentPassword, newPassword }),
    resetMyMfa: (currentPassword: string, code: string) => request<void>('POST', '/api/v1/users/me/mfa/reset', { currentPassword, code }),
    getDashboardSummary: (environmentId?: string | null) =>
      request<DashboardSummary>('GET', `/api/v1/dashboard/summary${environmentId ? `?environmentId=${encodeURIComponent(environmentId)}` : ''}`),
    listEnvironments: () => request<EnvironmentInfo[]>('GET', '/api/v1/environments'),
    listProjects: () => request<ProjectInfo[]>('GET', '/api/v1/projects'),
    createProject: (body: SaveProject) => request<ProjectInfo>('POST', '/api/v1/projects', body),
    createEnvironment: (body: SaveEnvironment) => request<EnvironmentInfo>('POST', '/api/v1/environments', body),
    updateEnvironment: (id: string, body: SaveEnvironment) => request<EnvironmentInfo>('PUT', `/api/v1/environments/${encodeURIComponent(id)}`, body),
    deleteEnvironment: (id: string) => request<void>('DELETE', `/api/v1/environments/${encodeURIComponent(id)}`),
    listContainers: (serverId?: string) =>
      request<Container[]>('GET', `/api/v1/docker/containers${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    requestLogs: (id: string, body: { tail: number; sinceMinutes: number | null }) =>
      request<OperationAccepted>('POST', `/api/v1/docker/containers/${encodeURIComponent(id)}/logs`, body),
    saveSettings: (id: string, body: ContainerSettings) =>
      request<OperationAccepted>('PUT', `/api/v1/docker/containers/${encodeURIComponent(id)}/settings`, body),
    requestResources: (serverId: string) =>
      request<OperationAccepted>('POST', `/api/v1/docker/servers/${encodeURIComponent(serverId)}/resources`),
    listStacks: () => request<DockerStack[]>('GET', '/api/v1/docker/stacks'),
    stackAction: (serverId: string, project: string, action: string) =>
      request<OperationAccepted[]>('POST', `/api/v1/docker/stacks/${encodeURIComponent(serverId)}/${encodeURIComponent(project)}/${action}`),
    containerAction: (id: string, action: ContainerAction, idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/docker/containers/${encodeURIComponent(id)}/${action}`, undefined,
        { 'Idempotency-Key': idempotencyKey }),
    listDatabases: (serverId?: string) =>
      request<Database[]>('GET', `/api/v1/databases${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    diagnose: (serverId: string, kind: DiagnosticsKind, orderBy?: QueryOrder) =>
      request<OperationAccepted>('POST', `/api/v1/databases/servers/${encodeURIComponent(serverId)}/diagnostics`, { kind, orderBy: orderBy ?? null }),
    fixOptions: (databaseId: string) => request<OperationAccepted>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/fix-options`),
    createDatabase: (serverId: string, body: CreateDatabase) =>
      request<OperationAccepted>('POST', `/api/v1/databases/servers/${encodeURIComponent(serverId)}`, body),
    listBackups: (databaseId: string) => request<Backup[]>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/backups?take=50`),
    requestBackup: (databaseId: string, type: 'Full' | 'Log', idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/backups`, { type },
        { 'Idempotency-Key': idempotencyKey }),
    getRecoveryWindow: (databaseId: string) => request<RecoveryWindow>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/recovery-window`),
    previewPointInTime: (databaseId: string, body: PointInTimeRequest) =>
      request<PointInTimePlan>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/point-in-time/preview`, body),
    requestPointInTime: (databaseId: string, body: PointInTimeRequest, idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/point-in-time`, body, { 'Idempotency-Key': idempotencyKey }),
    listPointInTimeRestores: (databaseId: string) =>
      request<PointInTimeRestore[]>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/point-in-time`),
    getBackupPolicy: (databaseId: string) => request<BackupPolicy>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/backup-policy`),
    saveBackupPolicy: (databaseId: string, body: SaveBackupPolicy) =>
      request<BackupPolicy>('PUT', `/api/v1/databases/${encodeURIComponent(databaseId)}/backup-policy`, body),
    listRestoreTests: (databaseId: string) => request<RestoreTest[]>('GET', `/api/v1/databases/${encodeURIComponent(databaseId)}/restore-tests?take=20`),
    requestRestoreTest: (databaseId: string, idempotencyKey: string) =>
      request<OperationAccepted>('POST', `/api/v1/databases/${encodeURIComponent(databaseId)}/restore-tests`, undefined, { 'Idempotency-Key': idempotencyKey }),
    listServerDetails: async (environmentId?: string | null) => (await request<{ items: ServerDetail[] }>('GET',
      `/api/v1/servers?pageSize=200${environmentId ? `&environmentId=${encodeURIComponent(environmentId)}` : ''}`)).items,
    registerServer: (body: CreateServer) => request<RegisterServerResult>('POST', '/api/v1/servers', body),
    getServerMetrics: (id: string) => request<MetricSample[]>('GET', `/api/v1/servers/${encodeURIComponent(id)}/metrics?take=30`),
    setMaintenance: (id: string, enabled: boolean) => request<void>('POST', `/api/v1/servers/${encodeURIComponent(id)}/maintenance`, { enabled }),
    updateServer: (id: string, body: CreateServer) => request<ServerDetail>('PUT', `/api/v1/servers/${encodeURIComponent(id)}`, body),
    removeServer: (id: string, reason: string) => request<void>('DELETE', `/api/v1/servers/${encodeURIComponent(id)}?reason=${encodeURIComponent(reason)}`),
    revokeAgent: (agentId: string, reason: string) => request<void>('POST', `/api/v1/agents/${encodeURIComponent(agentId)}/revoke`, { reason }),
    listServers: async () => (await request<{ items: ServerSummary[] }>('GET', '/api/v1/servers?pageSize=200')).items,
    listSyncGroups: () => request<SyncGroup[]>('GET', '/api/v1/sync-groups'),
    listSyncOperations: (groupId: string) =>
      request<SyncOperation[]>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/operations?take=100`),
    createSyncGroup: (body: CreateSyncGroup) => request<SyncGroup>('POST', '/api/v1/sync-groups', body),
    addSyncSecondary: (groupId: string, body: SyncSecondary) =>
      request<SyncGroup>('POST', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/secondaries`, body),
    pauseSyncGroup: (groupId: string) => request<SyncGroup>('POST', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/pause`),
    changeShippingPath: (groupId: string, memberId: string, shippingPath: string, agentEndpoint: string | null = null) =>
      request<SyncGroup>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/members/${encodeURIComponent(memberId)}/shipping-path`, { shippingPath, agentEndpoint }),
    removeSyncGroup: (groupId: string, reason: string) =>
      request<void>('DELETE', `/api/v1/sync-groups/${encodeURIComponent(groupId)}?reason=${encodeURIComponent(reason)}`),
    browseFolders: (serverId: string) => request<OperationAccepted>('POST', `/api/v1/servers/${encodeURIComponent(serverId)}/shipping-folders/browse`),
    testShippingPath: (serverId: string, path: string) =>
      request<OperationAccepted>('POST', `/api/v1/servers/${encodeURIComponent(serverId)}/shipping-folders/test`, { path }),
    getOperation: (id: string) => request<Operation>('GET', `/api/v1/operations/${encodeURIComponent(id)}`),
    resumeSyncGroup: (groupId: string) => request<SyncGroup>('POST', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/resume`),
    saveFailoverSettings: (groupId: string, body: FailoverSettings) =>
      request<SyncGroup>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/failover-settings`, body),
    getSqlRouting: (groupId: string) => request<SqlRouting>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/sql-routing`),
    saveSqlRouting: (groupId: string, port: number, serverIds: string[]) =>
      request<SqlRouting>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/sql-routing`, { port, serverIds }),
    getAutomaticFailover: (groupId: string) =>
      request<AutomaticFailover>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/automatic-failover`),
    saveAutomaticFailover: (groupId: string, body: AutomaticFailoverSettings) =>
      request<AutomaticFailover>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/automatic-failover`, body),
    getQuorum: (groupId: string) => request<Quorum>('GET', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/quorum`),
    rehearseFailover: (groupId: string, targetServerId: string, planned: boolean) =>
      request<Rehearsal>('POST', '/api/v1/failovers/rehearsals', { groupId, targetServerId, planned }),
    listRehearsals: (groupId: string) => request<Rehearsal[]>('GET', `/api/v1/failovers/rehearsals?groupId=${encodeURIComponent(groupId)}`),
    validateFailover: (groupId: string, targetServerId: string, planned: boolean) =>
      request<FailoverValidation>('POST', '/api/v1/failovers/validate', { groupId, targetServerId, planned }),
    requestFailover: (body: CreateFailover) => request<Failover>('POST', '/api/v1/failovers', body),
    requestRebuild: (groupId: string, serverId: string, shippingPath: string) =>
      request<Failover>('POST', '/api/v1/failbacks', { groupId, serverId, shippingPath }),
    listFailovers: (groupId?: string) =>
      request<Failover[]>('GET', `/api/v1/failovers?take=50${groupId ? `&groupId=${encodeURIComponent(groupId)}` : ''}`),
    failoverAction: (id: string, action: 'approve' | 'execute' | 'resume' | 'cancel', mfaCode?: string) =>
      request<Failover>('POST', `/api/v1/failovers/${encodeURIComponent(id)}/${action}`, mfaCode ? { mfaCode } : undefined),
    saveSingleOperator: (groupId: string, enabled: boolean, mfaCode?: string) =>
      request<void>('PUT', `/api/v1/sync-groups/${encodeURIComponent(groupId)}/single-operator`, { enabled, mfaCode: mfaCode ?? null }),
    listOperations: (serverId?: string) =>
      request<Operation[]>('GET', `/api/v1/docker/operations${serverId ? `?serverId=${encodeURIComponent(serverId)}` : ''}`),
    // ---- Sprint 7 (SDD §17.6) ----
    getApplicationSettings: () => request<ApplicationSettings>('GET', '/api/v1/applications/settings'),
    listApplications: () => request<MonitoredApplication[]>('GET', '/api/v1/applications'),
    createApplication: (body: SaveApplication) => request<MonitoredApplication>('POST', '/api/v1/applications', body),
    updateApplication: (appId: string, body: SaveApplication) => request<MonitoredApplication>('PUT', `/api/v1/applications/${id(appId)}`, body),
    deleteApplication: (appId: string) => request<void>('DELETE', `/api/v1/applications/${id(appId)}`),
    listChecks: (appId: string, endpointId?: string) =>
      request<HealthCheck[]>('GET', `/api/v1/applications/${id(appId)}/checks?take=200${endpointId ? `&endpointId=${id(endpointId)}` : ''}`),
    listOutages: (appId: string) => request<Outage[]>('GET', `/api/v1/applications/${id(appId)}/outages`),
    getAvailability: (appId: string, days = 7) => request<Availability>('GET', `/api/v1/applications/${id(appId)}/availability?days=${days}`),
    scheduleMaintenance: (appId: string, startsAt: string, endsAt: string, reason: string) =>
      request<MonitoredApplication>('POST', `/api/v1/applications/${id(appId)}/maintenance`, { startsAt, endsAt, reason }),
    endMaintenance: (appId: string, windowId: string) =>
      request<MonitoredApplication>('DELETE', `/api/v1/applications/${id(appId)}/maintenance/${id(windowId)}`),
    listAlertRules: () => request<AlertRule[]>('GET', '/api/v1/alert-rules'),
    updateAlertRule: (key: string, body: { warning: number; critical: number; consecutiveSamples: number; enabled: boolean }) =>
      request<AlertRule>('PUT', `/api/v1/alert-rules/${id(key)}`, body),
    listActiveAlerts: () => request<AlertStateItem[]>('GET', '/api/v1/alerts'),
    listIncidents: (status?: 'open' | 'resolved') => request<Incident[]>('GET', `/api/v1/incidents?take=200${status ? `&status=${status}` : ''}`),
    getIncident: (incidentId: string) => request<Incident>('GET', `/api/v1/incidents/${id(incidentId)}`),
    getIncidentMetrics: (days = 30) => request<IncidentMetrics>('GET', `/api/v1/incidents/metrics?days=${days}`),
    getIncidentReport: (incidentId: string) => text(`/api/v1/incidents/${id(incidentId)}/report`),
    acknowledgeIncident: (incidentId: string) => request<Incident>('POST', `/api/v1/incidents/${id(incidentId)}/acknowledge`),
    assignIncident: (incidentId: string, assignee: string) => request<Incident>('POST', `/api/v1/incidents/${id(incidentId)}/assign`, { assignee }),
    addIncidentNote: (incidentId: string, noteText: string) => request<Incident>('POST', `/api/v1/incidents/${id(incidentId)}/notes`, { text: noteText }),
    resolveIncident: (incidentId: string, rootCause: string) => request<Incident>('POST', `/api/v1/incidents/${id(incidentId)}/resolve`, { rootCause }),
    listChannels: () => request<NotificationChannel[]>('GET', '/api/v1/notification-channels'),
    saveChannel: (kind: string, body: SaveChannel) => request<NotificationChannel>('PUT', `/api/v1/notification-channels/${id(kind.toLowerCase())}`, body),
    getAcronis: () => request<AcronisIntegration>('GET', '/api/v1/integrations/acronis'),
    saveAcronis: (body: SaveAcronisIntegration) => request<AcronisIntegration>('PUT', '/api/v1/integrations/acronis', body),
    testAcronis: () => request<AcronisSyncResult>('POST', '/api/v1/integrations/acronis/test'),
    syncAcronis: () => request<AcronisSyncResult>('POST', '/api/v1/integrations/acronis/sync'),
    listAcronisWorkloads: () => request<AcronisWorkload[]>('GET', '/api/v1/integrations/acronis/workloads'),
    listAcronisAccounts: () => request<AcronisAccount[]>('GET', '/api/v1/integrations/acronis/accounts'),
    createAcronisAccount: (body: SaveAcronisAccount) => request<AcronisAccount>('POST', '/api/v1/integrations/acronis/accounts', body),
    updateAcronisAccount: (id: string, body: SaveAcronisAccount) =>
      request<AcronisAccount>('PUT', `/api/v1/integrations/acronis/accounts/${encodeURIComponent(id)}`, body),
    deleteAcronisAccount: (id: string) => request<void>('DELETE', `/api/v1/integrations/acronis/accounts/${encodeURIComponent(id)}`),
    testAcronisAccount: (id: string) => request<AcronisSyncResult>('POST', `/api/v1/integrations/acronis/accounts/${encodeURIComponent(id)}/test`),
    syncAcronisAccount: (id: string) => request<AcronisSyncResult>('POST', `/api/v1/integrations/acronis/accounts/${encodeURIComponent(id)}/sync`),
    testChannel: (kind: string) => request<{ ok: boolean; error: string | null }>('POST', `/api/v1/notification-channels/${id(kind.toLowerCase())}/test`),
    listDeliveries: () => request<NotificationDelivery[]>('GET', '/api/v1/notification-deliveries?take=100'),
    listAudit: (filter: AuditFilter) => request<AuditPage>('GET', `/api/v1/audit${auditQuery(filter)}`),
    verifyAudit: () => request<AuditVerification>('GET', '/api/v1/audit/verify'),
    exportCheckpoints: async () => new Blob([JSON.stringify(await request<unknown>('GET', '/api/v1/audit/checkpoints'), null, 2)], { type: 'application/json' }),
    exportAudit: (filter: AuditFilter) => download(`/api/v1/audit/export${auditQuery({ ...filter, before: undefined, take: undefined })}`),
    getSharedKey: async () => (await request<{ sharedKey: string }>('POST', '/api/v1/auth/manage/2fa', {})).sharedKey,
    enableTwoFactor: (code: string) =>
      request<{ recoveryCodes: string[] }>('POST', '/api/v1/auth/manage/2fa', { enable: true, twoFactorCode: code, resetSharedKey: false }),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;
