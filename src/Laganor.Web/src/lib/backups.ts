import type { BackupCopy, BackupItem, Reason, Operation, ProtectionTarget, RestorePoint, RetentionStanding, SourceProtection } from './api/types';
import { checkRunSummary } from './checkVerdict';
import { formatDuration, formatUtc, utcDate } from './format';
import type { Tone } from './tone';

export type Translate = (key: string, params?: Record<string, string | number>) => string;

export const stripDays = 7;
const dayMs = 86_400_000;

export interface StripTick {
  left: number;
  label: string;
}

export interface Strip {
  ticks: StripTick[];
  axis: string[];
}

export function restorePointStrip(points: readonly Pick<RestorePoint, 'startedUtc' | 'unit'>[], now: Date): Strip {
  const end = now.getTime();
  const start = end - stripDays * dayMs;
  const ticks = points
    .map((point) => ({ time: new Date(point.startedUtc).getTime(), unit: point.unit, at: point.startedUtc }))
    .filter((point) => Number.isFinite(point.time) && point.time >= start && point.time <= end)
    .sort((a, b) => a.time - b.time)
    .map((point) => ({ left: Math.round(((point.time - start) / (end - start)) * 1000) / 10, label: `${point.unit} ${formatUtc(point.at)}` }));
  const axis: string[] = [];
  for (let day = stripDays; day >= 0; day--) {
    axis.push(utcDate(new Date(end - day * dayMs)).slice(5));
  }
  return { ticks, axis };
}

export interface Blocker {
  key: string;
  params?: Record<string, string | number>;
}

export function backupBlockers(protection: SourceProtection | null, encryptionKnown = true): Blocker[] {
  if (protection === null) {
    return [];
  }
  const blockers: Blocker[] = [];
  if (!protection.targets.some((target) => target.usable)) {
    blockers.push({ key: protection.targets.length === 0 ? 'backup.block.noTarget' : 'backup.block.noUsableTarget' });
  }
  if (encryptionKnown && protection.encryptionEnabled && (protection.activeKeyId ?? null) === null) {
    blockers.push({ key: 'backup.block.noKey' });
  }
  return blockers;
}

export type Unusual = 'disabled' | 'running' | 'jobRunning' | 'unsaved' | 'checksFailed';

export function unusual(protection: SourceProtection | null): Unusual[] {
  if (protection === null) {
    return [];
  }
  const reasons: Unusual[] = [];
  if (!protection.enabled) {
    reasons.push('disabled');
  }
  if ((protection.runningOperationId ?? null) !== null) {
    reasons.push('running');
  }
  if ((protection.checks?.errors ?? 0) > 0) {
    reasons.push('checksFailed');
  }
  return reasons;
}

export function jobUnusual(protection: SourceProtection | null, job: { runningOperationId: string | null; unsaved: boolean }): Unusual[] {
  const reasons: Unusual[] = [];
  if (job.unsaved) {
    reasons.push('unsaved');
  }
  if (protection !== null && !protection.enabled) {
    reasons.push('disabled');
  }
  if (job.runningOperationId !== null) {
    reasons.push('jobRunning');
  }
  if ((protection?.checks?.errors ?? 0) > 0) {
    reasons.push('checksFailed');
  }
  return reasons;
}

export function usableTargets(targets: readonly ProtectionTarget[]): ProtectionTarget[] {
  return targets.filter((target) => target.usable);
}

export type OutcomeName = 'succeeded' | 'completed-with-errors' | 'failed' | 'cancelled';

export function outcomeTone(outcome: OutcomeName | null | undefined): Tone {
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

export function itemTone(item: Pick<BackupItem, 'status'>): Tone {
  switch (item.status) {
    case 'failed':
      return 'bad';
    case 'partial':
      return 'warn';
    case 'skipped':
      return 'none';
    default:
      return 'calm';
  }
}

export function copyTone(copy: Pick<BackupCopy, 'state'>): Tone {
  switch (copy.state) {
    case 'failed':
    case 'missing':
      return 'bad';
    case 'uploading':
      return 'run';
    case 'deleted':
      return 'none';
    default:
      return 'calm';
  }
}

export function storedOn(item: Pick<BackupItem, 'copies'>): string[] {
  return item.copies.filter((copy) => copy.state === 'committed').map((copy) => copy.targetName ?? copy.targetId);
}

export function storedSize(item: Pick<BackupItem, 'copies'>): number | null {
  const committed = item.copies.filter((copy) => copy.state === 'committed');
  return committed.length === 0 ? null : Math.max(...committed.map((copy) => copy.ciphertextSize));
}

export function retentionLines(standing: RetentionStanding | null | undefined, t: Translate): string[] {
  if (standing === null || standing === undefined) {
    return [];
  }
  if (standing.expired) {
    return [standing.newest ? t('retention.newestOnly') : t('retention.expired')];
  }
  return standing.rules.map((rule) =>
    rule.untilUtc == null ? t(`retention.rule.${rule.rule}`) : t('retention.ruleUntil', { rule: t(`retention.rule.${rule.rule}`), date: formatUtcMinutes(rule.untilUtc) })
  );
}

export function retentionText(standing: RetentionStanding | null | undefined, t: Translate): string {
  return retentionLines(standing, t).join(', ');
}

export function formatUtcMinutes(value: string): string {
  const text = formatUtc(value);
  return text === '' ? '' : `${text.slice(0, 16)}Z`;
}

export function shortDuration(milliseconds: number | null | undefined, t: Translate, days: (count: number) => string): string {
  if (milliseconds == null || !Number.isFinite(milliseconds) || milliseconds < 0) {
    return '';
  }
  if (milliseconds < 1000) {
    return t('unit.milliseconds', { count: Math.round(milliseconds) });
  }
  if (milliseconds < 60_000) {
    return t('unit.seconds', { count: Math.round(milliseconds / 1000) });
  }
  return formatDuration(milliseconds / 1000, days);
}

export function unitReason(item: Pick<BackupItem, 'reason' | 'copies'>): Reason | null {
  if (item.reason?.code === 'core.copy-failed') {
    return item.copies.find((copy) => copy.state !== 'committed' && copy.reason != null)?.reason ?? item.reason;
  }
  return item.reason ?? null;
}

export function failureReason<T extends { reason?: { message: string } | null; copies: { reason?: { message: string } | null; state?: string | null }[] }>(item: T): string | null {
  return item.copies.find((copy) => copy.state !== 'committed' && copy.reason != null)?.reason?.message ?? item.reason?.message ?? null;
}

export function finishedOperationText(operation: Pick<Operation, 'kind' | 'state' | 'errorMessage' | 'errorCode'> & Partial<Pick<Operation, 'result'>>, t: Translate): string {
  const summary = operation.kind === 'preflight' && operation.state === 'succeeded' ? checkRunSummary(operation.result) : null;
  if (summary !== null) {
    if (summary.errors > 0) {
      return summary.warnings > 0
        ? t('operation.checks.failedWithWarnings', { errors: summary.errors, warnings: summary.warnings })
        : t('operation.checks.failed', { errors: summary.errors });
    }
    return summary.warnings > 0 ? t('operation.checks.review', { warnings: summary.warnings }) : t('operation.checks.passed');
  }
  const prefix = operation.kind === 'backup' ? 'operation.backupState.' : 'operation.state.';
  const state = t(prefix + operation.state);
  if (operation.state !== 'failed' && operation.state !== 'completed-with-errors') {
    return state;
  }
  const reason = operation.errorMessage ?? operation.errorCode ?? null;
  return reason === null ? state : t('operation.withReason', { state, reason });
}

export function percentOf(progress: unknown): number | null {
  if (typeof progress !== 'object' || progress === null) {
    return null;
  }
  const value = (progress as Record<string, unknown>).runPercent;
  return typeof value === 'number' && Number.isFinite(value) ? Math.max(0, Math.min(100, Math.floor(value))) : null;
}
