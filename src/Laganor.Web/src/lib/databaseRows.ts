import type { Source, Unit, UnitRestorePoint } from './api/types';

export interface DatabaseRow {
  name: string;
  system: boolean;
  state: string | null;
  online: boolean | null;
  sizeBytes: number | null;
  detailText: string | null;
  selected: boolean | null;
  latestUtc: string | null;
  restorePoints: number;
}

const same = (a: string, b: string): boolean => a.localeCompare(b, undefined, { sensitivity: 'accent' }) === 0;

export function databaseRows(units: readonly Unit[] | null, points: readonly UnitRestorePoint[], source: Pick<Source, 'databases'> | null): DatabaseRow[] {
  const databases = (units ?? []).filter((unit) => unit.kind === 'database');
  const rows: DatabaseRow[] = databases.map((unit) => {
    const point = points.find((entry) => entry.unitKind === 'database' && same(entry.unit, unit.name));
    return {
      name: unit.name,
      system: unit.system,
      state: unit.state ?? (unit.online ? 'online' : null),
      online: unit.online,
      sizeBytes: unit.sizeBytes,
      detailText: unit.detailText ?? null,
      selected: unit.selected,
      latestUtc: point?.latestUtc ?? null,
      restorePoints: point?.restorePoints ?? 0
    };
  });
  for (const point of points) {
    if (point.unitKind === 'database' && !rows.some((row) => same(row.name, point.unit))) {
      const listed = source?.databases.include.some((name) => same(name, point.unit)) ?? false;
      rows.push({
        name: point.unit,
        system: false,
        state: null,
        online: null,
        sizeBytes: null,
        detailText: null,
        selected: units === null ? (source?.databases.mode === 'explicit-list' ? listed : null) : false,
        latestUtc: point.latestUtc,
        restorePoints: point.restorePoints
      });
    }
  }
  return rows.sort((a, b) => Number(a.system) - Number(b.system) || a.name.localeCompare(b.name));
}
