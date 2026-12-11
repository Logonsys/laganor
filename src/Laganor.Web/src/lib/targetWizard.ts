import type { StepView } from './setup';

export type TargetStepKey = 'kind' | 'connection' | 'account' | 'test' | 'protection' | 'transfer' | 'retention' | 'checks';

export interface TargetStepFacts {
  hasAccount: boolean;
  editing: boolean;
  kindDone: boolean;
  connectionDone: boolean;
  accountDone: boolean;
  testDone: boolean;
  transferDone: boolean;
  retentionDone: boolean;
}

export interface TargetStep extends StepView {
  key: TargetStepKey;
}

export function targetSteps(facts: TargetStepFacts): TargetStep[] {
  const keys: { key: TargetStepKey; done: boolean }[] = [
    { key: 'kind', done: facts.kindDone },
    { key: 'connection', done: facts.connectionDone },
    ...(facts.hasAccount ? [{ key: 'account' as const, done: facts.accountDone }] : []),
    { key: 'test', done: facts.testDone || (facts.editing && facts.connectionDone && (!facts.hasAccount || facts.accountDone)) },
    { key: 'protection', done: true },
    { key: 'transfer', done: facts.transferDone },
    { key: 'retention', done: facts.retentionDone },
    { key: 'checks', done: false }
  ];
  let open = false;
  return keys.map((item, index) => {
    const state = item.done && !open ? 'done' : open ? 'not-started' : 'open';
    if (state === 'open') {
      open = true;
    }
    return { number: index + 1, key: item.key, state };
  });
}

export function stepNumberOf(steps: readonly TargetStep[], key: TargetStepKey): number | null {
  return steps.find((step) => step.key === key)?.number ?? null;
}

export function parseTargetStep(search: string, count: number): number | null {
  const value = new URLSearchParams(search).get('step');
  if (value === null || !/^[1-9][0-9]*$/.test(value)) {
    return null;
  }
  const number = Number(value);
  return number <= count ? number : null;
}
