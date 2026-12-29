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
  displayName?: string | null;
}

/** Usuário na tela de administração (SDD §40). */
export interface UserAccount {
  id: string;
  email: string;
  roles: string[];
  twoFactorEnabled: boolean;
  displayName: string | null;
  disabled: boolean;
}

export interface CreateUser {
  email: string;
  password: string;
  roles: string[];
  displayName: string | null;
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
  restartCount?: number | null;
  restartsInWindow?: number;
  restartLoop?: boolean;
  restartPolicy?: string | null;
  composeProject?: string | null;
  composeService?: string | null;
  ports?: string | null;
  networks?: string | null;
  mounts?: string | null;
  cpuLimit?: number | null;
  memoryLimitBytes?: number | null;
}

/** Stack do Compose (SDD §24, D25). */
export interface DockerStack {
  serverId: string;
  serverName: string;
  project: string;
  state: 'Running' | 'Partial' | 'Stopped' | string;
  containers: Container[];
}

/** Volumes e redes lidos na hora pelo agente (SDD §24, D24). */
export interface DockerResources {
  volumes: { name: string; driver?: string | null; mountpoint?: string | null; usedBy: string[] }[];
  networks: { name: string; driver?: string | null; scope?: string | null; subnet?: string | null; containers: string[] }[];
}

export interface ContainerSettings {
  cpus: number | null;
  memoryMb: number | null;
  restartPolicy: string | null;
}

export type ContainerAction = 'start' | 'stop' | 'restart' | 'remove';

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
  /** Opções e bloqueios (SDD §25). */
  autoClose?: boolean | null;
  autoShrink?: boolean | null;
  pageVerify?: string | null;
  optionWarnings?: string[];
  blockedSessions?: number | null;
  longestBlockSeconds?: number | null;
  /** Backup automático ligado no painel (SDD §30, D55). */
  automaticEnabled?: boolean;
}

export type DiagnosticsKind = 'queries' | 'blocking' | 'deadlocks';
export type QueryOrder = 'cpu' | 'duration' | 'reads';
export interface QueryStat {
  text: string; database: string | null; executions: number; totalCpuMs: number; totalDurationMs: number; totalLogicalReads: number;
  avgCpuMs: number; avgDurationMs: number; avgLogicalReads: number; lastExecution: string | null;
}
export interface BlockingSession {
  sessionId: number; blockedBy: number; isHeadBlocker: boolean; login: string | null; host: string | null; program: string | null;
  database: string | null; waitType: string | null; waitSeconds: number; status: string | null; text: string | null;
}
export interface DeadlockProcess { id: string; victim: boolean; database: string | null; login: string | null; host: string | null; text: string | null }
export interface DeadlockReport { at: string; processes: DeadlockProcess[] }
export interface CreateDatabase { name: string; recoveryModel: string; collation: string | null }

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

/** Endereço SQL fixo das aplicações (SDD §41). Sem servidores = desligado. */
export interface SqlRouting {
  port: number;
  servers: {
    serverId: string;
    serverName: string;
    state: string;
    endpoint: string | null;
    error: string | null;
    activeConnections: number;
    unreachable: string[];
    reportedAt: string | null;
  }[];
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
  generation?: number;
  writeEndpoint?: string | null;
  members?: SyncMember[] | null;
  witnesses?: { serverId: string; serverName: string }[] | null;
  /** Modo operador único (SDD §39): nulo = desligado. */
  singleOperatorEnabledBy?: string | null;
  singleOperatorEnabledAt?: string | null;
}

export interface SyncMember {
  memberId: string;
  serverId: string;
  serverName: string;
  role: 'Primary' | 'Secondary' | 'Fenced' | 'Rebuilding' | string;
  sqlEndpoint: string | null;
  shippingPath: string | null;
  /** Envio direto entre agentes (SDD §23): host:porta do recebedor mTLS do agente deste membro. */
  agentEndpoint?: string | null;
}

export interface QuorumVoter {
  voterId: string;
  name: string;
  kind: string;
  primaryUnavailable: boolean | null;
  consecutiveFailures: number;
  observedAt: string | null;
}

export interface Quorum {
  groupId: string;
  configured: boolean;
  reached: boolean;
  votes: number;
  required: number;
  voters: QuorumVoter[];
}

export interface FailoverValidation {
  allowed: boolean;
  reasons: string[];
  generation: number;
  recoveryPoint: string | null;
  primaryLastBackupAt: string | null;
  potentialLossSeconds: number | null;
  quorum: Quorum;
}

export interface FailoverStep {
  type: string;
  status: string;
  attempts: number;
  startedAt: string | null;
  finishedAt: string | null;
  detail: string | null;
  error: string | null;
}

export interface Failover {
  id: string;
  kind: 'Failover' | 'PlannedSwitchover' | 'Rebuild' | string;
  groupId: string;
  groupName: string;
  targetServerId: string;
  targetServerName: string;
  status: 'AwaitingApproval' | 'Running' | 'Blocked' | 'Succeeded' | 'Cancelled' | string;
  baseGeneration: number;
  requestedBy: string;
  requestedAt: string;
  fencingMethod: string | null;
  fencingEvidence: string | null;
  shippingPath: string | null;
  approvedBy: string | null;
  approvedAt: string | null;
  approvalExpiresAt: string | null;
  startedAt: string | null;
  finishedAt: string | null;
  recoveryPoint: string | null;
  observedRpoSeconds: number | null;
  observedRtoSeconds: number | null;
  nextStep: string | null;
  steps: FailoverStep[];
  isAutomatic?: boolean;
  selfApproved?: boolean;
  requestedById?: string | null;
}

/** Failover automático por grupo (SDD §22). */
export interface AutomaticFailover {
  groupId: string;
  enabled: boolean;
  detectionSeconds: number;
  maxDataLossSeconds: number;
  cooldownMinutes: number;
  preferredTargetServerId: string | null;
  enabledBy: string | null;
  enabledAt: string | null;
  state: 'Disabled' | 'Monitoring' | 'Suspect' | 'Blocked' | 'Triggered' | string;
  reasons: string[];
  secondsRemaining: number | null;
  suspectedSince: string | null;
  targetServerName: string | null;
  primarySelfFenced: boolean;
}

export interface AutomaticFailoverSettings {
  enabled: boolean;
  detectionSeconds: number;
  maxDataLossSeconds: number;
  cooldownMinutes: number;
  preferredTargetServerId: string | null;
}

export interface CreateFailover {
  groupId: string;
  targetServerId: string;
  planned: boolean;
  fencingMethod?: string | null;
  fencingEvidence?: string | null;
  formerPrimaryShippingPath?: string | null;
}

export interface FailoverSettings {
  endpoints: { serverId: string; sqlEndpoint: string; agentEndpoint?: string | null }[];
  witnessServerIds: string[];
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
  secondaries: { serverId: string; shippingPath: string; agentEndpoint?: string | null }[];
  synchronizationIntervalSeconds?: number;
  warningLagSeconds?: number;
  criticalLagSeconds?: number;
}

export interface ServerSummary {
  id: string;
  name: string;
  status: string;
  privateIp?: string | null;
}

/** Secundário a incluir num grupo (SDD §35): pasta compartilhada ou endereço do agente para envio direto. */
export interface SyncSecondary {
  serverId: string;
  shippingPath: string;
  agentEndpoint?: string | null;
}

// ---- Sprint 7: aplicações, alertas, incidentes, notificações, auditoria (SDD §17) ----

export type EndpointKind = 'Live' | 'Ready' | 'Startup' | 'Dependencies';
export type HealthState = 'Unknown' | 'Healthy' | 'Degraded' | 'Down' | 'Maintenance';

export interface HealthEndpointInput {
  kind: EndpointKind | string;
  url: string;
  expectedStatus?: number;
  timeoutMs?: number;
  slowMs?: number;
  intervalSeconds?: number;
  authHeader?: string | null;
}

export interface HealthEndpoint {
  id: string;
  kind: EndpointKind | string;
  url: string;
  expectedStatus: number;
  timeoutMs: number;
  slowMs: number;
  intervalSeconds: number;
  hasAuthHeader: boolean;
  health: HealthState | string;
  consecutiveFailures: number;
  lastDurationMs: number | null;
  lastError: string | null;
  lastCheckAt: string | null;
  certificateExpiresAt: string | null;
}

export interface MaintenanceWindow {
  id: string;
  startsAt: string;
  endsAt: string;
  reason: string;
  createdBy: string;
}

export interface MonitoredApplication {
  id: string;
  name: string;
  environmentId: string;
  description: string | null;
  syncGroupId: string | null;
  dependencies: string[];
  health: HealthState | string;
  availability24h: number | null;
  endpoints: HealthEndpoint[];
  maintenance: MaintenanceWindow[];
  createdAt: string;
}

export interface SaveApplication {
  name: string;
  environmentId: string;
  description?: string | null;
  syncGroupId?: string | null;
  dependencies?: string[];
  endpoints: HealthEndpointInput[];
}

export interface HealthCheck {
  endpointId: string;
  at: string;
  up: boolean;
  statusCode: number | null;
  durationMs: number;
  error: string | null;
}

export interface Outage {
  endpointId: string;
  kind: string;
  startedAt: string;
  endedAt: string | null;
  durationSeconds: number;
  lastError: string | null;
}

export interface Availability {
  days: number;
  percent: number | null;
  observedSeconds: number;
  downSeconds: number;
}

export interface AlertRule {
  key: string;
  name: string;
  warning: number;
  critical: number;
  consecutiveSamples: number;
  lowerIsWorse: boolean;
  enabled: boolean;
}

export interface AlertStateItem {
  ruleKey: string;
  resource: string;
  rootResource: string;
  rootName: string;
  level: 'Normal' | 'Warning' | 'Critical' | string;
  message: string;
  since: string;
  updatedAt: string;
}

export interface IncidentAlert {
  ruleKey: string;
  resource: string;
  level: string;
  peakLevel: string;
  message: string;
  raisedAt: string;
  updatedAt: string;
}

export interface IncidentEvent {
  at: string;
  kind: string;
  actor: string;
  text: string;
}

export interface Incident {
  id: string;
  number: number;
  title: string;
  rootResource: string;
  rootName: string;
  status: 'Open' | 'Acknowledged' | 'Resolved' | string;
  severity: 'Warning' | 'Critical' | string;
  assignee: string | null;
  rootCause: string | null;
  autoResolved: boolean;
  openedAt: string;
  acknowledgedAt: string | null;
  resolvedAt: string | null;
  alerts: IncidentAlert[];
  timeline: IncidentEvent[];
}

export interface IncidentMetrics {
  days: number;
  total: number;
  open: number;
  meanTimeToAcknowledgeSeconds: number | null;
  meanTimeToResolveSeconds: number | null;
}

export type ChannelKind = 'Email' | 'Telegram' | 'Webhook' | 'WhatsApp';

export interface NotificationChannel {
  kind: ChannelKind | string;
  enabled: boolean;
  settings: Record<string, string>;
  secretConfigured: boolean;
  lastSentAt: string | null;
  lastError: string | null;
}

export interface SaveChannel {
  enabled: boolean;
  settings: Record<string, string>;
  /** null mantém o segredo atual; '' apaga. */
  secret: string | null;
}

export interface NotificationDelivery {
  id: string;
  channel: string;
  event: string;
  subject: string;
  status: 'Pending' | 'Sent' | 'Failed' | string;
  attempts: number;
  createdAt: string;
  sentAt: string | null;
  lastError: string | null;
}

export interface AuditEntry {
  sequence: number;
  at: string;
  actor: string;
  origin: string;
  action: string;
  target: string;
  result: string;
  details: string | null;
}

export interface AuditPage {
  items: AuditEntry[];
  chainValid: boolean;
  nextBefore: number | null;
}

export interface AuditFilter {
  actor?: string;
  action?: string;
  target?: string;
  from?: string;
  to?: string;
  before?: number;
  take?: number;
}

/** Teste de restauração em banco isolado (CT019, SDD §18.4). */
export interface RestoreTest {
  id: string;
  status: 'Pending' | 'Dispatched' | 'Running' | 'Succeeded' | 'Failed' | 'Expired' | string;
  requestedBy: string | null;
  requestedAt: string;
  finishedAt: string | null;
  fullFile: string | null;
  logsApplied: number | null;
  recoveryPoint: string | null;
  checkDb: string | null;
  rows: number | null;
  durationMs: number | null;
  error: string | null;
}

// Projetos e ambientes (SDD §19.1)
export interface EnvironmentInfo {
  id: string;
  projectId: string;
  projectName: string;
  name: string;
  kind: string;
  description: string | null;
  servers: number;
  applications: number;
}

export interface ProjectInfo {
  id: string;
  name: string;
  company: string;
  description: string | null;
  environments: EnvironmentInfo[];
}

export interface SaveProject { name: string; company: string | null; description: string | null }
export interface SaveEnvironment { projectId: string; name: string; kind: string; description: string | null }

/** Política de backup de um banco (SDD §19.2). Horários "HH:mm" em UTC; restoreTestDay em inglês (Sunday…) ou nulo. */
export interface SaveBackupPolicy {
  /** Backup automático pelo agente (SDD §30, D55); desligado por padrão. */
  automaticEnabled?: boolean;
  fullAtUtc: string;
  fullEnabled: boolean;
  logIntervalSeconds: number;
  differentialIntervalHours: number;
  monthlyDay: number;
  monthlyAtUtc: string;
  fullRetentionDays: number;
  differentialRetentionDays: number;
  logRetentionDays: number;
  monthlyRetentionMonths: number;
  retentionEnabled: boolean;
  restoreTestDay: string | null;
  restoreTestAtUtc: string;
}

export interface BackupPolicy extends SaveBackupPolicy {
  databaseId: string;
  databaseName: string;
  isDefault: boolean;
  updatedAt: string | null;
  updatedBy: string | null;
}

/** Restauração a ponto no tempo (SDD §20). */
export interface PointInTimeRequest { pointInTime: string; targetDatabase: string | null }
export interface RecoveryWindow { earliest: string | null; latest: string | null }
export interface PointInTimePlan {
  pointInTime: string;
  targetDatabase: string;
  usesStopAt: boolean;
  files: { fileName: string; type: string; finishedAt: string; sizeBytes: number }[];
  totalBytes: number;
}
export interface PointInTimeRestore {
  id: string;
  status: string;
  requestedBy: string | null;
  requestedAt: string;
  finishedAt: string | null;
  pointInTime: string | null;
  targetDatabase: string | null;
  filesRestored: number | null;
  checkDb: string | null;
  rows: number | null;
  durationMs: number | null;
  error: string | null;
}

/** Tela Servidores (SDD §21). */
export interface ServerDetail {
  id: string;
  name: string;
  hostname: string;
  privateIp: string;
  publicIp: string | null;
  environmentId: string;
  provider: string | null;
  datacenter: string | null;
  purpose: string | null;
  operatingSystem: string | null;
  cpuCount: number | null;
  memoryBytes: number | null;
  storageBytes: number | null;
  status: string;
  lastHeartbeatAt: string | null;
  agentId: string | null;
  agentVersion: string | null;
  agentRevoked: boolean;
  metrics: Metrics | null;
}
export interface CreateServer {
  name: string;
  hostname: string | null;
  privateIp: string;
  publicIp: string | null;
  environmentId: string;
  provider: string | null;
  datacenter: string | null;
  purpose: string | null;
}
export interface RegisterServerResult { server: ServerDetail; enrollmentToken: string; enrollmentTokenExpiresAt: string; agentGatewayUrl?: string | null }
export interface MetricSample { cpuPercent: number; memoryPercent: number; diskPercent: number; collectedAt: string }

/** Ensaio guiado de failover (RF113, SDD §26). */
export interface RehearsalStep { type: string; status: 'Ok' | 'Warning' | 'Blocked' | string; title: string; explanation: string }
export interface Rehearsal {
  id: string; groupId: string; groupName: string; targetServerId: string; targetServerName: string; planned: boolean; ready: boolean;
  steps: RehearsalStep[]; estimatedRtoSeconds: number; rtoBasis: string; estimatedLossSeconds: number | null; blockers: string[];
  quorum: Quorum; requestedBy: string; at: string;
}

/** Checkpoint assinado da auditoria (SDD §26, D36–D37). */
export interface AuditCheckpoint { sequence: number; entryHash: string; entryAt: string; createdAt: string; keyId: string; signature: string; payload: string }
export interface AuditVerification {
  chainValid: boolean; checkpointsValid: boolean; entries: number; checkpoints: number; lastCheckpoint: AuditCheckpoint | null;
  keyId: string; problem: string | null; checkedAt: string;
}
export interface ApplicationSettings { healthCheckRetentionDays: number }

// Acronis Cyber Protect Cloud (SDD §28)
export interface AcronisIntegration {
  configured: boolean; enabled: boolean; datacenterUrl: string | null; clientId: string | null; tenantId: string | null;
  secretConfigured: boolean; lastSyncAt: string | null; lastAttemptAt: string | null; lastError: string | null; machines: number; syncMinutes: number;
}
export interface SaveAcronisIntegration { enabled: boolean; datacenterUrl: string; clientId: string; tenantId: string | null; clientSecret: string | null }
export interface AcronisSyncResult { ok: boolean; machines: number; added: number; removed: number; error: string | null }
export interface AcronisWorkload {
  id: string; externalId: string; name: string; status: string; statusLevel: number; plans: string | null; hasBackupPlan: boolean;
  lastBackupRun: string | null; lastBackupSuccess: string | null; nextBackupRun: string | null; hoursSinceSuccess: number | null;
  serverId: string | null; serverName: string | null; removed: boolean; updatedAt: string;
  integrationId: string; integrationName: string | null;
}
/** Uma conta do Acronis (SDD §32). O segredo nunca volta. */
export interface AcronisAccount {
  id: string; name: string; enabled: boolean; datacenterUrl: string; clientId: string; tenantId: string | null;
  secretConfigured: boolean; lastSyncAt: string | null; lastAttemptAt: string | null; lastError: string | null; machines: number; syncMinutes: number;
}
export interface SaveAcronisAccount { name: string; enabled: boolean; datacenterUrl: string; clientId: string; tenantId: string | null; clientSecret: string | null }
