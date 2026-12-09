export interface Metrics {
  cpuPercent: number;
  memoryPercent: number;
  diskPercent: number;
  collectedAt: string;
}

export interface Server {
  id: string;
  name: string;
  status: string;
  purpose?: string | null;
  metrics?: Metrics | null;
}

export interface DashboardSummary {
  serversTotal: number;
  serversOnline: number;
  serversOffline: number;
  serversPending: number;
  serversMaintenance: number;
  servers: Server[];
  generatedAt: string;
  containersRunning?: number;
  containersStopped?: number;
}

export interface CurrentUser {
  id: string;
  email: string;
  roles: string[];
  permissions: string[];
  twoFactorEnabled: boolean;
  mfaRequired: boolean;
  mfaSatisfied: boolean;
}

export type LoginResult =
  | { status: 'ok'; accessToken: string }
  | { status: 'requiresTwoFactor' }
  | { status: 'invalid' };

export interface Container {
  id: string;
  serverId: string;
  serverName: string;
  shortId: string;
  name: string;
  image: string;
  state: string;
  status?: string | null;
  startedAt?: string | null;
  cpuPercent?: number | null;
  memoryBytes?: number | null;
  reportedAt: string;
}

export type ContainerAction = 'start' | 'stop' | 'restart';

export interface OperationAccepted {
  operationId: string;
  status: string;
  operationType: string;
  message: string;
}

export interface Operation {
  id: string;
  serverId?: string | null;
  operationType: string;
  status: string;
  target?: string | null;
  requestedBy?: string | null;
  createdAt: string;
  finishedAt?: string | null;
  result?: string | null;
  error?: string | null;
}

export interface BackupChain {
  state: string;
  recoveryPoint?: string | null;
  brokenAfterLsn?: string | null;
  logsSinceFull: number;
  lastFullAt?: string | null;
  lastLogAt?: string | null;
}

export interface Database {
  id: string;
  serverId: string;
  serverName: string;
  instanceName: string;
  name: string;
  version: string;
  edition: string;
  isExpress: boolean;
  state: string;
  recoveryModel: string;
  dataSizeBytes: number;
  logSizeBytes: number;
  logUsedBytes?: number | null;
  activeConnections: number;
  expressLimitStatus: string;
  expressUsagePercent: number;
  backupChain: BackupChain;
  reportedAt: string;
}

export interface Backup {
  id: string;
  databaseId: string;
  serverId: string;
  databaseName: string;
  backupType: string;
  status: string;
  fileName?: string | null;
  sizeBytes: number;
  sha256?: string | null;
  firstLsn: string;
  lastLsn: string;
  startedAt: string;
  finishedAt: string;
  durationSeconds: number;
  error?: string | null;
  operationId?: string | null;
}

export interface Replica {
  memberId: string;
  serverId: string;
  serverName: string;
  shippingPath: string;
  databaseName: string;
  state: string;
  sqlState: string | null;
  lagSeconds: number | null;
  recoveryPoint: string | null;
  pendingFiles: number;
  restoredLsn: string | null;
  blockReason: string | null;
  lastError: string | null;
  reportedAt: string | null;
}

export interface SyncGroup {
  id: string;
  name: string;
  primaryServerId: string;
  primaryServerName: string;
  databases: string[];
  state: string;
  isPaused: boolean;
  synchronizationIntervalSeconds: number;
  warningLagSeconds: number;
  criticalLagSeconds: number;
  maxLagSeconds: number | null;
  lastSuccessfulRestoreAt: string | null;
  replicas: Replica[];
  createdAt: string;
}

export interface SyncOperation {
  id: string;
  memberId: string;
  serverName: string;
  databaseName: string;
  type: string;
  fileName: string;
  firstLsn: string | null;
  lastLsn: string | null;
  succeeded: boolean;
  message: string | null;
  occurredAt: string;
}

export interface CreateSyncGroup {
  name: string;
  primaryServerId: string;
  databases: string[];
  secondaries: { serverId: string; shippingPath: string }[];
  synchronizationIntervalSeconds?: number;
  warningLagSeconds?: number;
  criticalLagSeconds?: number;
}

export interface ServerSummary {
  id: string;
  name: string;
  status: string;
}
