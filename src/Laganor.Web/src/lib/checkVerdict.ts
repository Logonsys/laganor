import type { PreflightCheck } from './api/types';
import type { Tone } from './tone';

export type VerdictKind = 'blocked' | 'acknowledge' | 'ready' | 'outdated';

export interface CheckVerdict {
  kind: VerdictKind;
  tone: Tone;
  problems: PreflightCheck[];
  pending: PreflightCheck[];
  passed: PreflightCheck[];
  acknowledged: PreflightCheck[];
}

export interface CheckRunSummary {
  errors: number;
  warnings: number;
}

function waits(check: Pick<PreflightCheck, 'status'>): boolean {
  return check.status === 'warning' || check.status === 'skipped';
}

export function checkVerdict(
  checks: readonly PreflightCheck[],
  current: boolean,
  acknowledged: (check: PreflightCheck) => boolean
): CheckVerdict {
  const problems = checks.filter((check) => check.status === 'error');
  const waiting = checks.filter(waits);
  const pending = waiting.filter((check) => !acknowledged(check));
  const done = waiting.filter((check) => acknowledged(check));
  const passed = checks.filter((check) => check.status === 'ok');
  if (!current) {
    return { kind: 'outdated', tone: 'warn', problems, pending, passed, acknowledged: done };
  }
  if (problems.length > 0) {
    return { kind: 'blocked', tone: 'bad', problems, pending, passed, acknowledged: done };
  }
  if (pending.length > 0) {
    return { kind: 'acknowledge', tone: 'warn', problems, pending, passed, acknowledged: done };
  }
  return { kind: 'ready', tone: 'none', problems, pending, passed, acknowledged: done };
}

export function orderedChecks(verdict: CheckVerdict): PreflightCheck[] {
  return [...verdict.problems, ...verdict.pending, ...verdict.acknowledged];
}

export function checkRunSummary(result: unknown): CheckRunSummary | null {
  if (typeof result !== 'object' || result === null) {
    return null;
  }
  const errors = (result as Record<string, unknown>).errors;
  const warnings = (result as Record<string, unknown>).warnings;
  return typeof errors === 'number' && typeof warnings === 'number' ? { errors, warnings } : null;
}

export function summaryTone(summary: CheckRunSummary): Tone {
  if (summary.errors > 0) {
    return 'bad';
  }
  return summary.warnings > 0 ? 'warn' : 'calm';
}
