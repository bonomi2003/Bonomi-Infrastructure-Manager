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
