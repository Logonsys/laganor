import { describe, expect, it } from 'vitest';
import { backTarget, continueTarget, isReachable, resolveStep } from './setup';
import { parseTargetStep, targetSteps, type TargetStepFacts } from './targetWizard';

const none: TargetStepFacts = { hasAccount: false, editing: false, kindDone: false, connectionDone: false, accountDone: false, testDone: false, transferDone: true, retentionDone: true };
const keys = (facts: Partial<TargetStepFacts>): string[] => targetSteps({ ...none, ...facts }).map((step) => `${step.key}:${step.state}`);

describe('add a storage target, one step at a time', () => {
  it('shows the account step only for kinds that connect an account and opens the first unfinished step', () => {
    expect(keys({})).toEqual(['kind:open', 'connection:not-started', 'test:not-started', 'protection:not-started', 'transfer:not-started', 'retention:not-started', 'checks:not-started']);
    expect(keys({ hasAccount: true, kindDone: true, connectionDone: true }).slice(0, 4)).toEqual(['kind:done', 'connection:done', 'account:open', 'test:not-started']);
    expect(keys({ hasAccount: true, kindDone: true, connectionDone: true, accountDone: true, testDone: true }).slice(3)).toEqual([
      'test:done',
      'protection:done',
      'transfer:done',
      'retention:done',
      'checks:open'
    ]);
  });

  it('blocks the later steps after an earlier one changes and lets an edit skip the test until the connection changes', () => {
    const changed = targetSteps({ ...none, kindDone: true, connectionDone: true, testDone: false });
    expect(isReachable(changed, 3)).toBe(true);
    expect(isReachable(changed, 5)).toBe(false);
    expect(resolveStep(changed, 6)).toBe(3);
    expect(continueTarget(changed, 2)).toBe(3);
    expect(backTarget(changed, 3)).toBe(2);
    expect(keys({ editing: true, kindDone: true, connectionDone: true })[2]).toBe('test:done');
    expect(keys({ editing: true, kindDone: true, connectionDone: true, retentionDone: false })[5]).toBe('retention:open');
  });

  it('reads only a step number that exists', () => {
    expect(parseTargetStep('?step=3', 7)).toBe(3);
    expect(parseTargetStep('?step=9', 7)).toBeNull();
    expect(parseTargetStep('?step=x', 7)).toBeNull();
  });
});
