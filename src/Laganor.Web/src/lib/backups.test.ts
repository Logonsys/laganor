import { describe, expect, it } from 'vitest';
import type { SourceProtection, Unit, UnitRestorePoint } from './api/types';
import { backupBlockers, copyTone, finishedOperationText, itemTone, outcomeTone, percentOf, restorePointStrip, retentionText, storedOn, storedSize, unusual } from './backups';
import { databaseRows } from './databaseRows';
import { progressText, readProgress, readSnapshot } from './progress.svelte';
import { targetChoiceProblem } from './targetChoice';

const t = (key: string, params?: Record<string, string | number>): string => (params === undefined ? key : `${key}${JSON.stringify(params)}`);

const protection = (overrides: Partial<SourceProtection>): SourceProtection => ({
  generatedUtc: '2026-12-02T12:00:00Z',
  enabled: true,
  allTargets: true,
  targets: [{ id: 'nas', name: 'NAS share', kind: 'filesystem', enabled: true, usable: true, problem: null }],
  encryptionEnabled: true,
  activeKeyId: 'aaaa-bbbb',
  latestRestorePointUtc: null,
  earliestRestorePointUtc: null,
  restorePoints: 0,
  plaintextBytes: 0,
  storedBytes: 0,
  lastRun: null,
  lastSuccess: null,
  runningOperationId: null,
  checks: null,
  units: [],
  recent: [],
  ...overrides
});

describe('back up now', () => {
  it('blocks a backup that cannot store anything and says why', () => {
    expect(backupBlockers(protection({}))).toEqual([]);
    expect(backupBlockers(protection({ targets: [] }))).toEqual([{ key: 'backup.block.noTarget' }]);
    expect(backupBlockers(protection({ targets: [{ id: 'nas', name: 'NAS', kind: 'filesystem', enabled: false, usable: false, problem: null }] }))).toEqual([{ key: 'backup.block.noUsableTarget' }]);
    expect(backupBlockers(protection({ activeKeyId: null }))).toEqual([{ key: 'backup.block.noKey' }]);
    expect(backupBlockers(protection({ activeKeyId: null, encryptionEnabled: false }))).toEqual([]);
    expect(backupBlockers(null)).toEqual([]);
  });

  it('asks only when something unusual applies', () => {
    expect(unusual(protection({}))).toEqual([]);
    expect(unusual(protection({ enabled: false, runningOperationId: 'op-1', checks: { runUtc: '2026-12-02T10:00:00Z', startedBy: 'admin', total: 3, passed: 2, errors: 1, warnings: 0, unacknowledged: 0 } }))).toEqual(['disabled', 'running', 'checksFailed']);
  });
});

describe('progress and outcome', () => {
  it('reads the run percent from events and from the snapshot on the operation', () => {
    expect(readProgress('backup', { data: { phase: 'uploading', unit: 'Sales', index: 2, total: 3, percent: 40, runPercent: 62 } })).toEqual({ percent: 62, phase: 'uploading', unit: 'Sales', index: 2, total: 3 });
    expect(readSnapshot({ kind: 'backup', progress: { phase: 'backing-up', unit: 'hr', index: 1, total: 2, runPercent: 12 } })?.percent).toBe(12);
    expect(readSnapshot({ kind: 'backup', progress: null })).toBeNull();
    expect(percentOf({ runPercent: 140 })).toBe(100);
    expect(percentOf(null)).toBeNull();
  });

  it('shows the transfer progress of verify, download and copy tasks', () => {
    const copy = readProgress('copy', { data: { phase: 'uploading', completed: 30, total: 120, targetId: 'archive' } });
    expect(copy).toEqual({ percent: 25, phase: 'uploading', unit: null, index: null, total: null });
    expect(progressText('copy', copy, t)).toBe('progress.percent{"percent":25,"text":"phase.copy.uploading"}');
    expect(progressText('download', readProgress('download', { data: { phase: 'downloading', completed: 5, total: 10 } }), t)).toBe('progress.percent{"percent":50,"text":"phase.restore.downloading"}');
    expect(readProgress('verify', { data: { phase: 'verifying', completed: 0, total: 0 } })?.percent).toBeNull();
    expect(readProgress('sweep', { data: { phase: 'x' } })).toBeNull();
  });

  it('words a finished backup with its reason', () => {
    expect(finishedOperationText({ kind: 'backup', state: 'succeeded', errorMessage: null, errorCode: null }, t)).toBe('operation.backupState.succeeded');
    expect(finishedOperationText({ kind: 'backup', state: 'failed', errorMessage: 'The root folder does not exist.', errorCode: 'filesystem.root-missing' }, t)).toBe(
      'operation.withReason{"state":"operation.backupState.failed","reason":"The root folder does not exist."}'
    );
    expect(finishedOperationText({ kind: 'backup', state: 'completed-with-errors', errorMessage: null, errorCode: 'storage.access-denied' }, t)).toContain('storage.access-denied');
    expect(finishedOperationText({ kind: 'probe', state: 'cancelled', errorMessage: null, errorCode: null }, t)).toBe('operation.state.cancelled');
  });

  it('words a finished check run by what the checks found, not by the task having run', () => {
    const checks = (errors: number, warnings: number) =>
      finishedOperationText({ kind: 'preflight', state: 'succeeded', errorMessage: null, errorCode: null, result: { ready: errors === 0, errors, warnings, checks: [] } }, t);
    expect(checks(0, 0)).toBe('operation.checks.passed');
    expect(checks(0, 2)).toBe('operation.checks.review{"warnings":2}');
    expect(checks(1, 0)).toBe('operation.checks.failed{"errors":1}');
    expect(checks(1, 3)).toBe('operation.checks.failedWithWarnings{"errors":1,"warnings":3}');
    expect(finishedOperationText({ kind: 'preflight', state: 'failed', errorMessage: 'Timed out.', errorCode: null }, t)).toContain('operation.state.failed');
  });

  it('colours only exceptions', () => {
    expect(outcomeTone('succeeded')).toBe('calm');
    expect(outcomeTone('completed-with-errors')).toBe('warn');
    expect(outcomeTone('failed')).toBe('bad');
    expect(outcomeTone('cancelled')).toBe('none');
    expect(itemTone({ status: 'partial' })).toBe('warn');
    expect(itemTone({ status: 'success' })).toBe('calm');
    expect(copyTone({ state: 'missing' })).toBe('bad');
    expect(copyTone({ state: 'committed' })).toBe('calm');
  });
});

describe('catalog views', () => {
  const copy = (targetId: string, state: 'committed' | 'failed', size: number) => ({
    targetId,
    targetName: targetId.toUpperCase(),
    state,
    ciphertextSize: size,
    committedUtc: null,
    lockedUntilUtc: null,
    attempts: 1,
    reason: null,
    retention: null
  });

  it('names where a backup was stored and how big it is there', () => {
    const item = { copies: [copy('nas', 'committed', 2048), copy('s3', 'failed', 0)] };
    expect(storedOn(item)).toEqual(['NAS']);
    expect(storedSize(item)).toBe(2048);
    expect(storedSize({ copies: [copy('s3', 'failed', 0)] })).toBeNull();
  });

  it('explains why a backup is kept', () => {
    expect(retentionText({ rules: [{ rule: 'daily', untilUtc: '2026-12-09T00:00:00Z' }, { rule: 'keep-last', untilUtc: null }], newest: false, expired: false, expiresUtc: null }, t)).toBe(
      'retention.ruleUntil{"rule":"retention.rule.daily","date":"2026-12-09 00:00Z"}, retention.rule.keep-last'
    );
    expect(retentionText({ rules: [], newest: true, expired: true, expiresUtc: null }, t)).toBe('retention.newestOnly');
    expect(retentionText({ rules: [], newest: false, expired: true, expiresUtc: null }, t)).toBe('retention.expired');
    expect(retentionText(null, t)).toBe('');
  });

  it('places the restore points of the last seven days on the strip', () => {
    const now = new Date('2026-12-02T12:00:00Z');
    const strip = restorePointStrip(
      [
        { unit: 'Sales', startedUtc: '2026-11-25T12:00:00Z' },
        { unit: 'Sales', startedUtc: '2026-11-29T00:00:00Z' },
        { unit: 'Sales', startedUtc: '2026-12-02T12:00:00Z' },
        { unit: 'Old', startedUtc: '2026-11-20T12:00:00Z' }
      ],
      now
    );
    expect(strip.ticks.map((tick) => tick.left)).toEqual([0, 50, 100]);
    expect(strip.axis).toEqual(['11-25', '11-26', '11-27', '11-28', '11-29', '11-30', '12-01', '12-02']);
  });

  it('joins the live databases with their restore points', () => {
    const units: Unit[] = [
      { name: 'sales', kind: 'database', sizeBytes: 100, online: true, system: false, state: 'online', selected: true, detailText: 'Full' },
      { name: 'postgres', kind: 'database', sizeBytes: 50, online: true, system: true, state: 'online', selected: false, detailText: null },
      { name: '@globals', kind: 'globals', sizeBytes: 0, online: true, system: false, state: null, selected: true, detailText: null }
    ];
    const points: UnitRestorePoint[] = [
      { unit: 'Sales', unitKind: 'database', latestUtc: '2026-12-02T10:00:00Z', latestArtifactId: 'a1', plaintextSize: 100, restorePoints: 3 },
      { unit: 'gone', unitKind: 'database', latestUtc: '2026-11-02T10:00:00Z', latestArtifactId: 'a0', plaintextSize: 10, restorePoints: 1 }
    ];
    const rows = databaseRows(units, points, { databases: { mode: 'all-user-databases', include: [], exclude: [], includeSystemDatabases: false } });
    expect(rows.map((row) => [row.name, row.selected, row.restorePoints])).toEqual([
      ['gone', false, 1],
      ['sales', true, 3],
      ['postgres', false, 0]
    ]);
    const offline = databaseRows(null, points, { databases: { mode: 'explicit-list', include: ['Sales'], exclude: [], includeSystemDatabases: false } });
    expect(offline.map((row) => [row.name, row.selected, row.sizeBytes])).toEqual([
      ['gone', false, null],
      ['Sales', true, null]
    ]);
  });

  it('validates the choice of storage targets', () => {
    const targets = [
      { id: 'nas', enabled: true },
      { id: 'old', enabled: false }
    ];
    expect(targetChoiceProblem('all', [], targets)).toBeNull();
    expect(targetChoiceProblem('picked', [], targets)).toBe('targets.problem.nonePicked');
    expect(targetChoiceProblem('picked', ['old'], targets)).toBe('targets.problem.pickedDisabled');
    expect(targetChoiceProblem('picked', ['old', 'nas'], targets)).toBeNull();
  });
});
