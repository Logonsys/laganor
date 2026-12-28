import type { Source, Unit, UnitRestorePoint } from './api/types';
import { resolveNames } from './databaseNames';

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

export function databaseRows(units: readonly Unit[] | null, points: readonly UnitRestorePoint[], source: Pick<Source, 'databases'> | null): DatabaseRow[] {
  const databases = (units ?? []).filter((unit) => unit.kind === 'database');
  const names = databases.map((unit) => unit.name);
  const stored = points.filter((point) => point.unitKind === 'database');
  const joined = new Set<UnitRestorePoint>();
  const rows: DatabaseRow[] = databases.map((unit) => {
    const point = stored.find((entry) => entry.unit === unit.name) ?? stored.find((entry) => resolveNames([entry.unit], names).has(unit.name));
    if (point !== undefined) {
      joined.add(point);
    }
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
  for (const point of stored) {
    if (!joined.has(point)) {
      const listed = resolveNames(source?.databases.include ?? [], [point.unit]).has(point.unit);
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
