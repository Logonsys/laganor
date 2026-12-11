import { describe, expect, it } from 'vitest';
import type { RestoreEvaluation, RestorePlanStep, RestoreTimeline } from './api/types';
import { defaultName, laneKinds, lanes, parseUtcInput, pendingAcknowledgements, planRows, startBlocker, timeProblem } from './restore';

function step(number: number, kind: RestorePlanStep['kind'], started: string, target = 'Cold'): RestorePlanStep {
  return {
    step: number,
    artifactId: `a${number}`,
    kind,
    startedUtc: started,
    finishedUtc: started,
    plaintextSize: 100,
    downloadBytes: 110,
    targetId: target,
    targetName: target,
    keyId: 'k1',
    encrypted: true,
    integrity: { kind: 'checksum', atUtc: null }
  };
}

function evaluation(patch: Partial<RestoreEvaluation> = {}): RestoreEvaluation {
  return {
    sourceId: 'erp',
    database: 'Billing',
    plan: { pointUtc: '2026-12-01T09:15:00Z', stopsAtPoint: true, downloadBytes: 1, files: 1, plaintextBytes: 1, steps: [] },
    problem: null,
    fallback: null,
    readOptions: [],
    cheapestTargetId: null,
    earliestUtc: null,
    latestUtc: null,
    pointInTimeAllowed: true,
    pointInTimeReason: null,
    targetSourceId: 'erp',
    targetServer: 'ERP',
    targetDatabase: 'Billing',
    mode: 'new-database',
    dataFolder: null,
    logFolder: null,
    fieldErrors: [],
    checks: [],
    acknowledgementsNeeded: [],
    confirmationNeeded: null,
    canStart: true,
    ...patch
  };
}

describe('restore pane rules', () => {
  it('reads a UTC time only in the documented form and refuses impossible dates', () => {
    expect(parseUtcInput('2026-12-01 09:15:00')?.toISOString()).toBe('2026-12-01T09:15:00.000Z');
    expect(parseUtcInput('2026-12-01T09:15')?.toISOString()).toBe('2026-12-01T09:15:00.000Z');
    expect(parseUtcInput('2026-02-30 00:00:00')).toBeNull();
    expect(parseUtcInput('1 December')).toBeNull();
  });

  it('checks a point in time against the restorable range', () => {
    const earliest = '2026-11-30T03:00:00Z';
    const latest = '2026-12-01T14:28:11Z';
    expect(timeProblem('nonsense', earliest, latest)).toBe('invalid');
    expect(timeProblem('2026-11-29 23:00:00', earliest, latest)).toBe('before');
    expect(timeProblem('2026-12-01 14:30:00', earliest, latest)).toBe('after');
    expect(timeProblem('2026-12-01 09:15:00', earliest, latest)).toBeNull();
  });

  it('suggests a new name from the database and the day', () => {
    expect(defaultName('Billing', new Date('2026-12-01T10:00:00Z'))).toBe('Billing_restore_1201');
    expect(defaultName('My DB', new Date('2026-12-01T10:00:00Z'))).toBe('My_DB_restore_1201');
  });

  it('groups consecutive logs from the same target into one row', () => {
    const rows = planRows([step(1, 'full', '2026-11-30T03:00:00Z'), step(2, 'differential', '2026-12-01T06:00:00Z'), step(3, 'log', '2026-12-01T06:15:00Z'), step(4, 'log', '2026-12-01T06:30:00Z'), step(5, 'log', '2026-12-01T06:45:00Z', 'NAS')]);
    expect(rows.map((row) => [row.first, row.last, row.kind, row.count, row.targetName])).toEqual([
      [1, 1, 'full', 1, 'Cold'],
      [2, 2, 'differential', 1, 'Cold'],
      [3, 4, 'log', 2, 'Cold'],
      [5, 5, 'log', 1, 'NAS']
    ]);
    expect(rows[2]?.download).toBe(220);
    expect(rows[2]?.takenTo).toBe('2026-12-01T06:30:00Z');
  });

  it('draws failed fulls, connected log stretches and the chosen point', () => {
    const timeline: RestoreTimeline = {
      database: 'Billing',
      fromUtc: '2026-12-01T00:00:00Z',
      toUtc: '2026-12-02T00:00:00Z',
      items: [
        { kind: 'full', startedUtc: '2026-12-01T00:00:00Z', finishedUtc: '2026-12-01T00:00:00Z', state: 'stored', artifactId: 'f', continues: false },
        { kind: 'log', startedUtc: '2026-12-01T06:00:00Z', finishedUtc: '2026-12-01T06:00:00Z', state: 'stored', artifactId: 'l1', continues: true },
        { kind: 'log', startedUtc: '2026-12-01T12:00:00Z', finishedUtc: '2026-12-01T12:00:00Z', state: 'stored', artifactId: 'l2', continues: true },
        { kind: 'full', startedUtc: '2026-12-01T18:00:00Z', finishedUtc: '2026-12-01T18:00:00Z', state: 'failed', artifactId: null, continues: false }
      ]
    };
    const drawn = lanes(timeline, new Date('2026-12-01T12:00:00Z'));
    expect(drawn.full.map((mark) => [mark.left, mark.state])).toEqual([
      [0, 'stored'],
      [75, 'failed']
    ]);
    expect(drawn.log).toEqual([{ left: 0, width: 50, state: 'stored', at: '2026-12-01T06:00:00Z' }]);
    expect(drawn.selected?.left).toBe(50);
    expect(drawn.axis).toEqual(['12-02']);
  });

  it('says why the restore cannot start, in order', () => {
    expect(startBlocker(null, false, [], '', false)).toBe('loading');
    expect(startBlocker(evaluation({ fieldErrors: [{ field: 'newName', code: 'x', message: 'x' }] }), true, [], '', false)).toBe('fields');
    expect(startBlocker(evaluation({ plan: null }), true, [], '', false)).toBe('problem');
    expect(startBlocker(evaluation({ checks: [{ code: 'key', status: 'failure', variant: 'missing' }] }), true, [], '', false)).toBe('blocked');
    const replace = evaluation({ acknowledgementsNeeded: ['data-loss'], confirmationNeeded: 'Billing', mode: 'replace' });
    expect(startBlocker(replace, true, [], 'Billing', false)).toBe('acknowledge');
    expect(pendingAcknowledgements(replace, ['data-loss'])).toEqual([]);
    expect(startBlocker(replace, true, ['data-loss'], 'billing', false)).toBe('confirm');
    expect(startBlocker(replace, true, ['data-loss'], 'Billing', false)).toBeNull();
    expect(startBlocker(replace, true, ['data-loss'], 'Billing', true)).toBe('busy');
  });
  it('draws a lane for every kind the engine takes for a database or for the whole server', () => {
    expect(laneKinds(null)).toEqual(['full', 'differential', 'log']);
    expect(laneKinds([{ kind: 'full', unit: 'database' }, { kind: 'full', unit: 'globals' }])).toEqual(['full']);
    expect(laneKinds([{ kind: 'full', unit: 'database' }, { kind: 'full', unit: 'instance' }, { kind: 'log', unit: 'instance' }])).toEqual(['full', 'log']);
  });
  it('starts the log span at the newest full before the first log, not at an older full', () => {
    const drawn = lanes(
      {
        database: 'warehouse',
        fromUtc: '2026-12-01T00:00:00Z',
        toUtc: '2026-12-09T00:00:00Z',
        items: [
          { kind: 'full', startedUtc: '2026-12-02T00:00:00Z', finishedUtc: '2026-12-02T00:00:00Z', state: 'stored', artifactId: null, continues: false },
          { kind: 'full', startedUtc: '2026-12-07T00:00:00Z', finishedUtc: '2026-12-07T00:00:00Z', state: 'stored', artifactId: null, continues: false },
          { kind: 'log', startedUtc: '2026-12-08T00:00:00Z', finishedUtc: '2026-12-08T00:00:00Z', state: 'stored', artifactId: null, continues: true },
          { kind: 'full', startedUtc: '2026-12-08T06:00:00Z', finishedUtc: '2026-12-08T06:00:00Z', state: 'stored', artifactId: null, continues: false },
          { kind: 'log', startedUtc: '2026-12-08T12:00:00Z', finishedUtc: '2026-12-08T12:00:00Z', state: 'stored', artifactId: null, continues: true }
        ]
      },
      null
    );
    expect(drawn.log).toHaveLength(1);
    expect(drawn.log[0]!.left).toBeCloseTo(75, 3);
    expect(drawn.log[0]!.left + drawn.log[0]!.width).toBeCloseTo(93.75, 3);
  });
});
