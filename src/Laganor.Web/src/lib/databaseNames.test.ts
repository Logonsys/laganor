import { describe, expect, it } from 'vitest';
import { databaseRows } from './databaseRows';
import { resolveNames } from './databaseNames';
import { unitsInScope } from './jobs';

describe('database names', () => {
  it('keeps databases apart whose names differ only in letter case', () => {
    expect([...resolveNames(['Orders'], ['Orders', 'orders'])]).toEqual(['Orders']);
    expect([...resolveNames(['Orders', 'orders'], ['Orders', 'orders'])]).toEqual(['Orders', 'orders']);
  });

  it('finds a name typed in another case when no database has exactly that name', () => {
    expect([...resolveNames(['SALES', 'gone'], ['Sales', 'Hr'])]).toEqual(['Sales']);
  });

  it('counts only the chosen one of two such databases in the scope of a job', () => {
    const units = ['Orders', 'orders'].map((name) => ({ name, sizeBytes: 1, ineligible: [] }));
    expect(unitsInScope({ kind: 'full', scope: 'chosen', databases: ['orders'] }, units).map((unit) => unit.name)).toEqual(['orders']);
  });

  it('gives each of two such databases its own restore points', () => {
    const units = ['Orders', 'orders'].map((name) => ({ name, kind: 'database' as const, system: false, online: true, sizeBytes: 1, selected: true }));
    const points = [
      { unit: 'orders', unitKind: 'database' as const, latestUtc: '2026-12-01T00:00:00Z', restorePoints: 4 },
      { unit: 'Orders', unitKind: 'database' as const, latestUtc: '2026-12-02T00:00:00Z', restorePoints: 2 }
    ];
    expect(new Map(databaseRows(units as never, points as never, null).map((row) => [row.name, row.restorePoints]))).toEqual(
      new Map([
        ['Orders', 2],
        ['orders', 4]
      ])
    );
  });

  it('still shows the backups of a database that is gone and differs only in letter case from one that is there', () => {
    const units = [{ name: 'Sales', kind: 'database' as const, system: false, online: true, sizeBytes: 1, selected: true }];
    const points = ['sales', 'Sales'].map((unit, index) => ({ unit, unitKind: 'database' as const, latestUtc: '2026-12-01T00:00:00Z', restorePoints: index + 1 }));
    expect(new Map(databaseRows(units as never, points as never, null).map((row) => [row.name, row.restorePoints]))).toEqual(
      new Map([
        ['Sales', 2],
        ['sales', 1]
      ])
    );
  });
});
