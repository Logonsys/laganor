import type { ActionOutcome } from './actionResult';
import type { Operation } from './api/types';
import { finishedOperationText } from './backups';
import { checkRunSummary } from './checkVerdict';

type Translate = (key: string, params?: Record<string, string | number>) => string;

function finishedAt(operation: Pick<Operation, 'finishedUtc'>): Date {
  return operation.finishedUtc == null ? new Date() : new Date(operation.finishedUtc);
}

export function backupOutcome(operation: Operation, t: Translate, name?: string): ActionOutcome {
  if (operation.state === 'running') {
    return { state: 'running', title: t('backup.startedTitle'), text: name === undefined ? t('backup.started') : t('jobs.run.started', { name }) };
  }
  const time = finishedAt(operation);
  const detail = operation.state !== 'succeeded' && operation.errorMessage != null ? operation.errorMessage : finishedOperationText(operation, t);
  const text = name === undefined ? detail : `${name}: ${detail}`;
  const code = operation.errorCode ?? null;
  switch (operation.state) {
    case 'succeeded':
      return { state: 'done', title: t('backup.finishedTitle'), text, time };
    case 'cancelled':
      return { state: 'failed', title: t('result.cancelled'), text, code, time };
    case 'completed-with-errors':
      return { state: 'failed', title: t('result.partial'), text, code, time };
    default:
      return { state: 'failed', title: t('backup.failedTitle'), text, code, time };
  }
}

export function checkSummaryOutcome(summary: { errors: number; warnings: number }, t: Translate, time: Date = new Date()): ActionOutcome {
  if (summary.errors > 0) {
    const text = summary.warnings > 0 ? t('operation.checks.failedWithWarnings', { errors: summary.errors, warnings: summary.warnings }) : t('operation.checks.failed', { errors: summary.errors });
    return { state: 'failed', title: t('checks.problemsTitle'), text, time };
  }
  return { state: 'done', title: t('checks.finishedTitle'), text: summary.warnings > 0 ? t('operation.checks.review', { warnings: summary.warnings }) : t('operation.checks.passed'), time };
}

export function checksOutcome(operation: Operation, t: Translate): ActionOutcome {
  if (operation.state === 'running') {
    return { state: 'running', title: t('checks.runningTitle'), text: t('checks.runningText') };
  }
  const time = finishedAt(operation);
  const text = finishedOperationText(operation, t);
  if (operation.state !== 'succeeded') {
    return { state: 'failed', title: t('checks.notFinishedTitle'), text, code: operation.errorCode ?? null, time };
  }
  const summary = checkRunSummary(operation.result);
  return summary !== null && summary.errors > 0 ? { state: 'failed', title: t('checks.problemsTitle'), text, time } : { state: 'done', title: t('checks.finishedTitle'), text, time };
}
