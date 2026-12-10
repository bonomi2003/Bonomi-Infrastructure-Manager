import type { Operation } from '../api/types';

export const FINISHED_OPERATION = ['Succeeded', 'Failed', 'Expired', 'Cancelled'];

/** Espera o agente responder a uma operação (o comando sai no próximo heartbeat, ~10 s). */
export async function waitForOperation(getOperation: (id: string) => Promise<Operation>, id: string, pollMs: number,
  timeoutMs = 90_000): Promise<Operation> {
  const until = Date.now() + timeoutMs;
  for (;;) {
    const op = await getOperation(id);
    if (FINISHED_OPERATION.includes(op.status)) return op;
    if (Date.now() > until) throw new Error('O agente não respondeu a tempo. Ele está online?');
    await new Promise((r) => setTimeout(r, pollMs));
  }
}
