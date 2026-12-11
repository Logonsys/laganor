import { api } from './app.svelte';
import type { Operation } from './api/types';

export const pollInterval = 500;

export async function waitForOperation(operationId: string, interval = pollInterval): Promise<Operation> {
  for (;;) {
    const operation = (await api.get<Operation>(`/operations/${encodeURIComponent(operationId)}`)).data;
    if (operation.state !== 'running') {
      return operation;
    }
    await new Promise((resolve) => setTimeout(resolve, interval));
  }
}
