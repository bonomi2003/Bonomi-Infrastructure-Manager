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
