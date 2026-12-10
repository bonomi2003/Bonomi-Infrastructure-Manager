import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr';

export type RealtimeEvent = 'serverChanged' | 'containersChanged' | 'operationChanged' | 'databasesChanged' | 'backupRecorded' | 'syncChanged' | 'failoverChanged'
  | 'applicationChanged' | 'incidentChanged';
export type RealtimeStatus = 'connecting' | 'connected' | 'disconnected';

/** Fonte de eventos em tempo real (RF010, SDD §13.5). Abstrata para permitir teste sem servidor. */
export interface RealtimeSource {
  subscribe(event: RealtimeEvent, handler: (payload: unknown) => void): () => void;
  status(): RealtimeStatus;
  onStatus(handler: (status: RealtimeStatus) => void): () => void;
}

class Emitter {
  private handlers = new Map<string, Set<(p: unknown) => void>>();
  private statusHandlers = new Set<(s: RealtimeStatus) => void>();
  current: RealtimeStatus = 'connecting';

  subscribe(event: string, handler: (p: unknown) => void) {
    if (!this.handlers.has(event)) this.handlers.set(event, new Set());
    this.handlers.get(event)!.add(handler);
    return () => { this.handlers.get(event)?.delete(handler); };
  }

  emit(event: string, payload: unknown) {
    this.handlers.get(event)?.forEach((h) => h(payload));
  }

  setStatus(s: RealtimeStatus) {
    this.current = s;
    this.statusHandlers.forEach((h) => h(s));
  }

  onStatus(handler: (s: RealtimeStatus) => void) {
    this.statusHandlers.add(handler);
    return () => { this.statusHandlers.delete(handler); };
  }
}

const events: RealtimeEvent[] = ['serverChanged', 'containersChanged', 'operationChanged', 'databasesChanged', 'backupRecorded', 'syncChanged', 'failoverChanged', 'applicationChanged', 'incidentChanged'];

/** Conexão com /hubs/dashboard: token via access_token, reconexão automática. */
export function createDashboardRealtime(baseUrl: string, getToken: () => string | null): RealtimeSource & { stop(): Promise<void> } {
  const emitter = new Emitter();
  const connection: HubConnection = new HubConnectionBuilder()
    .withUrl(`${baseUrl}/hubs/dashboard`, { accessTokenFactory: () => getToken() ?? '' })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(LogLevel.Warning)
    .build();

  for (const e of events) connection.on(e, (payload: unknown) => emitter.emit(e, payload));
  connection.onreconnecting(() => emitter.setStatus('connecting'));
  connection.onreconnected(() => emitter.setStatus('connected'));
  connection.onclose(() => emitter.setStatus('disconnected'));

  connection.start()
    .then(() => emitter.setStatus('connected'))
    .catch(() => emitter.setStatus('disconnected'));

  return {
    subscribe: (event, handler) => emitter.subscribe(event, handler),
    status: () => emitter.current,
    onStatus: (h) => emitter.onStatus(h),
    stop: async () => {
      if (connection.state !== HubConnectionState.Disconnected) await connection.stop();
    },
  };
}

/** Fonte controlada pelo teste. */
export function createFakeRealtime(initial: RealtimeStatus = 'disconnected'): RealtimeSource & { emit(event: RealtimeEvent, payload: unknown): void } {
  const emitter = new Emitter();
  emitter.current = initial;
  return {
    subscribe: (event, handler) => emitter.subscribe(event, handler),
    status: () => emitter.current,
    onStatus: (h) => emitter.onStatus(h),
    emit: (event, payload) => emitter.emit(event, payload),
  };
}
