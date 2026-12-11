import type { AuditRecord, Operation, OverviewWarning, Role } from './api/types';
import { checkRunSummary, summaryTone } from './checkVerdict';
import { canReadKeys } from './permissions';
import { hrefFor } from './router.svelte';
import { subjectKindOf, type Tone } from './tone';

export type RunOutcome = 'succeeded' | 'completed-with-errors' | 'failed' | 'cancelled';

const runOutcomes: readonly string[] = ['succeeded', 'completed-with-errors', 'failed', 'cancelled'];

export function runOutcome(operation: Pick<Operation, 'kind' | 'state' | 'result'>): RunOutcome | null {
  if (operation.kind !== 'backup' || operation.state !== 'succeeded') {
    return null;
  }
  const result = operation.result as unknown;
  const outcome = typeof result === 'object' && result !== null ? (result as Record<string, unknown>).outcome : undefined;
  return typeof outcome === 'string' && runOutcomes.includes(outcome) ? (outcome as RunOutcome) : null;
}

export function runOutcomeTone(outcome: RunOutcome): Tone {
  switch (outcome) {
    case 'failed':
      return 'bad';
    case 'completed-with-errors':
      return 'warn';
    case 'cancelled':
      return 'none';
    default:
      return 'calm';
  }
}

export function displayVersion(version: string): string {
  const plus = version.indexOf('+');
  return plus < 0 ? version : version.slice(0, plus);
}

export function operationTone(operation: Pick<Operation, 'kind' | 'state' | 'result'>): Tone {
  const outcome = runOutcome(operation);
  if (outcome !== null) {
    return runOutcomeTone(outcome);
  }
  const summary = operation.kind === 'preflight' && operation.state === 'succeeded' ? checkRunSummary(operation.result) : null;
  if (summary !== null) {
    return summaryTone(summary);
  }
  switch (operation.state) {
    case 'running':
      return 'run';
    case 'failed':
      return 'bad';
    case 'completed-with-errors':
      return 'warn';
    case 'cancelled':
      return 'none';
    default:
      return 'calm';
  }
}

export function outcomeTone(outcome: AuditRecord['outcome']): Tone {
  switch (outcome) {
    case 'failure':
      return 'bad';
    case 'denied':
      return 'warn';
    default:
      return 'calm';
  }
}

export interface SubjectLink {
  text: string;
  href: string | null;
}

export function subjectLink(
  warning: Pick<OverviewWarning, 'code' | 'subject'>,
  sources: ReadonlyMap<string, string>,
  targets: ReadonlyMap<string, string>,
  role: Role | null
): SubjectLink | null {
  const id = warning.subject;
  if (id === null || id === undefined || id === '') {
    return null;
  }
  switch (subjectKindOf(warning.code)) {
    case 'source':
      return { text: sources.get(id) ?? id, href: hrefFor({ name: 'source', id }) };
    case 'target':
      return { text: targets.get(id) ?? id, href: hrefFor({ name: 'target', id }) };
    case 'key':
      return { text: id, href: canReadKeys(role) ? hrefFor({ name: 'key', id }) : null };
    default:
      return { text: id, href: null };
  }
}
