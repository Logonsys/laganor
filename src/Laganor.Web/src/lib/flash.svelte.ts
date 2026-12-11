import type { OutcomeOf } from './actionResult';

class Flash {
  pending = $state<{ path: string; outcomeOf: OutcomeOf } | null>(null);
}

export const flash = new Flash();

export function flashOn(path: string, outcomeOf: OutcomeOf): void {
  flash.pending = { path, outcomeOf };
}
