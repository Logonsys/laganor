import { describe, expect, it } from 'vitest';
import type { DrillPlan, DrillReport } from './api/types';
import { drillCsv, drillCsvHeader, drillFormOf, drillRequestOf, hoursChoices, isDrillDirty } from './drill';

const plan = {
  sourceId: 'erp',
  stored: true,
  enabled: true,
  schedule: { repeat: 'on-days', days: ['sunday'], at: '04:00', interval: 1, cron: null, canonical: '0 0 4 ? * SUN' },
  selection: 'one-at-a-time',
  databases: [],
  targetSourceId: 'erp',
  targetSourceName: 'ERP',
  check: true,
  checkAvailable: true,
  checkName: 'DBCC CHECKDB',
  checkUnavailable: null,
  maxHours: 4,
  notify: 'failures',
  timeZone: 'Europe/Istanbul',
  nextRunUtc: null,
  nextDatabases: ['hr'],
  candidates: [],
  servers: [],
  latest: null,
  runningOperationId: null
} as unknown as DrillPlan;

describe('the drill plan form', () => {
  it('round-trips the plan and drops the chosen list unless databases are chosen', () => {
    const form = drillFormOf(plan);
    expect(drillRequestOf(form)).toEqual({
      enabled: true,
      schedule: { repeat: 'on-days', days: ['sunday'], at: '04:00', times: ['04:00'], interval: 1 },
      selection: 'one-at-a-time',
      databases: [],
      targetSourceId: 'erp',
      check: true,
      maxHours: 4,
      notify: 'failures'
    });
    expect(isDrillDirty(form, plan)).toBe(false);
    expect(isDrillDirty({ ...form, databases: ['sales'] }, plan)).toBe(false);
    expect(isDrillDirty({ ...form, selection: 'chosen', databases: ['sales'] }, plan)).toBe(true);
    expect(drillRequestOf({ ...form, selection: 'chosen', databases: ['sales'] }).databases).toEqual(['sales']);
    expect(isDrillDirty({ ...form, maxHours: 6 }, plan)).toBe(true);
  });

  it('keeps an unusual stored time limit among the choices', () => {
    expect(hoursChoices(4)).toEqual([1, 2, 3, 4, 6, 8, 12, 24]);
    expect(hoursChoices(5)).toEqual([1, 2, 3, 4, 5, 6, 8, 12, 24]);
  });
});

describe('the drill report file', () => {
  it('writes one guarded line per database with every figure', () => {
    const report = {
      run: { id: 7, sourceId: 'erp', trigger: 'schedule', startedBy: 'scheduler', startedUtc: '2026-12-13T01:00:00Z', targetSourceName: 'Test, server' },
      engineId: 'sqlserver',
      checkName: 'DBCC CHECKDB',
      items: [
        {
          database: '=sales',
          drillDatabase: 'sales_laganor_drill',
          outcome: 'passed',
          error: null,
          restoredPointUtc: '2026-12-13T00:45:00Z',
          pointAgeSeconds: 900,
          downloadMs: 1000,
          restoreMs: 2000,
          checkMs: 3000,
          totalMs: 6500,
          downloadBytes: 1024,
          checkOutcome: 'passed',
          checkErrors: 0,
          condition: 'drill-removed',
          steps: [{ kind: 'full', artifactId: 'a1', targetId: 'nas' }]
        },
        { database: 'hr', drillDatabase: null, outcome: 'skipped', error: { code: 'core.drill-name-taken' }, steps: [] }
      ]
    } as unknown as DrillReport;

    const lines = drillCsv(report).trimEnd().split('\r\n');

    expect(lines[0]).toBe(drillCsvHeader.join(','));
    expect(lines[1]).toBe(
      "7,2026-12-13 01:00:00Z,schedule,scheduler,\"Test, server\",'=sales,sales_laganor_drill,passed,,2026-12-13 00:45:00Z,900,1000,2000,3000,6500,1024,passed,0,drill-removed,full:a1@nas"
    );
    expect(lines[2]).toBe("7,2026-12-13 01:00:00Z,schedule,scheduler,\"Test, server\",hr,,skipped,core.drill-name-taken,,,,,,,,,,,");
  });
});
