import { describe, expect, it } from 'vitest';
import type { Operation } from './api/types';
import { displayVersion, operationTone, outcomeTone, runOutcome, subjectLink } from './display';

const operation = (overrides: Partial<Operation>): Operation => ({
  id: 'op-1',
  kind: 'backup',
  state: 'succeeded',
  sourceId: 'erp',
  targetId: null,
  artifactId: null,
  startedBy: 'admin',
  createdUtc: '2026-12-01T14:00:00Z',
  finishedUtc: '2026-12-01T14:01:00Z',
  cancelRequested: false,
  errorCode: null,
  errorMessage: null,
  progress: null,
  runId: 4,
  result: null,
  ...overrides
});

describe('display rules', () => {
  it('shows the run outcome of a finished backup instead of the operation state', () => {
    expect(runOutcome(operation({ result: { outcome: 'failed' } }))).toBe('failed');
    expect(operationTone(operation({ result: { outcome: 'failed' } }))).toBe('bad');
    expect(operationTone(operation({ result: { outcome: 'completed-with-errors' } }))).toBe('warn');
    expect(operationTone(operation({ result: { outcome: 'succeeded' } }))).toBe('calm');
    expect(runOutcome(operation({ kind: 'verify', result: { outcome: 'failed' } }))).toBeNull();
    expect(runOutcome(operation({ result: { outcome: 'exploded' } }))).toBeNull();
  });

  it('colours only exceptions', () => {
    expect(operationTone(operation({ state: 'running' }))).toBe('run');
    expect(operationTone(operation({ state: 'failed', kind: 'probe' }))).toBe('bad');
    expect(operationTone(operation({ state: 'cancelled' }))).toBe('none');
    expect(operationTone(operation({ state: 'succeeded', kind: 'probe' }))).toBe('calm');
    expect(outcomeTone('success')).toBe('calm');
    expect(outcomeTone('failure')).toBe('bad');
    expect(outcomeTone('denied')).toBe('warn');
  });

  it('drops build metadata from the version', () => {
    expect(displayVersion('0.1.0-alpha+7b5e05f')).toBe('0.1.0-alpha');
    expect(displayVersion('1.2.3')).toBe('1.2.3');
  });

  it('links warnings to the object they concern', () => {
    const sources = new Map([['erp', 'ERP production']]);
    const targets = new Map([['nas', 'NAS share']]);
    expect(subjectLink({ code: 'overview.last-run-failed', subject: 'erp' }, sources, targets, 'viewer')).toEqual({ text: 'ERP production', href: '/sources/erp' });
    expect(subjectLink({ code: 'overview.copies-missing', subject: 'nas' }, sources, targets, 'viewer')).toEqual({ text: 'NAS share', href: '/storage-targets/nas' });
    expect(subjectLink({ code: 'overview.escrow-unconfirmed', subject: 'k-1' }, sources, targets, 'operator')).toEqual({ text: 'k-1', href: null });
    expect(subjectLink({ code: 'overview.escrow-unconfirmed', subject: 'k-1' }, sources, targets, 'administrator')).toEqual({ text: 'k-1', href: '/keys/k-1' });
    expect(subjectLink({ code: 'overview.no-storage-target', subject: null }, sources, targets, 'administrator')).toBeNull();
  });
});
