import type { Artifact, ArtifactCopy, StorageTarget } from './api/types';
import { parseBound } from './audit';
import { formatUtc } from './format';
import type { Tone } from './tone';

export type CatalogKind = '' | 'full' | 'differential' | 'log';
export type CatalogTaken = 'all' | '7' | '30' | '365' | 'between';
export type CatalogState = '' | 'committed' | 'failed' | 'missing';

export interface CatalogFilters {
  unit: string;
  kind: CatalogKind;
  taken: CatalogTaken;
  from: string;
  to: string;
  target: string;
  state: CatalogState;
}

export const emptyCatalogFilters: CatalogFilters = { unit: '', kind: '', taken: '7', from: '', to: '', target: '', state: '' };

export type CatalogProblem = 'from' | 'to' | 'range';

export function catalogProblems(filters: CatalogFilters): CatalogProblem[] {
  if (filters.taken !== 'between') {
    return [];
  }
  const from = parseBound(filters.from, false);
  const to = parseBound(filters.to, true);
  const problems: CatalogProblem[] = [];
  if (from === 'invalid') {
    problems.push('from');
  }
  if (to === 'invalid') {
    problems.push('to');
  }
  if (from instanceof Date && to instanceof Date && from.getTime() >= to.getTime()) {
    problems.push('range');
  }
  return problems;
}

export function catalogQuery(sourceId: string, filters: CatalogFilters, now: Date): Record<string, string> {
  const query: Record<string, string> = { sourceId };
  if (filters.unit !== '') {
    query.unit = filters.unit;
  }
  if (filters.kind !== '') {
    query.backupKind = filters.kind;
  }
  if (filters.target !== '') {
    query.targetId = filters.target;
  }
  if (filters.state !== '') {
    query.state = filters.state;
  }
  if (filters.taken === 'between') {
    const from = parseBound(filters.from, false);
    const to = parseBound(filters.to, true);
    if (from instanceof Date) {
      query.from = from.toISOString();
    }
    if (to instanceof Date) {
      query.to = to.toISOString();
    }
  } else if (filters.taken !== 'all') {
    query.from = new Date(now.getTime() - Number(filters.taken) * 86_400_000).toISOString();
  }
  return query;
}

export type ArtifactCondition = 'stored' | 'partly' | 'failed' | 'missing' | 'deleted' | 'uploading';

export function artifactCondition(copies: readonly Pick<ArtifactCopy, 'state'>[]): ArtifactCondition {
  const states = copies.map((copy) => copy.state);
  const stored = states.filter((state) => state === 'committed').length;
  if (states.includes('missing')) {
    return 'missing';
  }
  if (stored === 0) {
    if (states.includes('uploading')) {
      return 'uploading';
    }
    return states.includes('failed') || states.length === 0 ? 'failed' : 'deleted';
  }
  return states.includes('failed') ? 'partly' : 'stored';
}

export function conditionTone(condition: ArtifactCondition): Tone {
  switch (condition) {
    case 'stored':
      return 'calm';
    case 'uploading':
      return 'run';
    case 'deleted':
      return 'none';
    case 'partly':
      return 'warn';
    default:
      return 'bad';
  }
}

export function storedBytes(copies: readonly Pick<ArtifactCopy, 'state' | 'ciphertextSize'>[]): number | null {
  const sizes = copies.filter((copy) => copy.state === 'committed').map((copy) => copy.ciphertextSize);
  return sizes.length === 0 ? null : Math.max(...sizes);
}

export function lockedUntil(copies: readonly Pick<ArtifactCopy, 'state' | 'retainUntilUtc'>[], now: Date): string | null {
  const locks = copies
    .filter((copy) => copy.state === 'committed' && copy.retainUntilUtc != null && new Date(copy.retainUntilUtc).getTime() > now.getTime())
    .map((copy) => copy.retainUntilUtc as string)
    .sort();
  return locks.length === 0 ? null : (locks[locks.length - 1] ?? null);
}

export interface CopyDestination {
  id: string;
  name: string;
}

export function copyDestinations(copies: readonly Pick<ArtifactCopy, 'targetId' | 'state'>[], targets: readonly Pick<StorageTarget, 'id' | 'name' | 'enabled'>[]): CopyDestination[] {
  const holding = new Set(copies.filter((copy) => copy.state === 'committed' || copy.state === 'uploading').map((copy) => copy.targetId));
  return targets.filter((target) => target.enabled && !holding.has(target.id)).map((target) => ({ id: target.id, name: target.name }));
}

export type CatalogColumn = 'taken' | 'unit' | 'kind' | 'size' | 'stored' | 'duration' | 'copies' | 'state' | 'key' | 'locked';

export const catalogColumns: readonly CatalogColumn[] = ['taken', 'unit', 'kind', 'size', 'stored', 'duration', 'copies', 'state', 'key', 'locked'];
export const fixedColumns: readonly CatalogColumn[] = ['taken', 'unit'];
export const defaultColumns: readonly CatalogColumn[] = ['taken', 'unit', 'kind', 'size', 'stored', 'duration', 'copies', 'state', 'key'];
export const columnsStorageKey = 'laganor.catalog.columns';

export function readColumns(stored: string | null): CatalogColumn[] {
  if (stored === null) {
    return [...defaultColumns];
  }
  const wanted = stored.split(',');
  const chosen = catalogColumns.filter((column) => fixedColumns.includes(column) || wanted.includes(column));
  return chosen.length <= fixedColumns.length && wanted.every((name) => !catalogColumns.includes(name as CatalogColumn)) ? [...defaultColumns] : chosen;
}

export function durationSeconds(artifact: Pick<Artifact, 'startedUtc' | 'finishedUtc'>): number | null {
  const seconds = (new Date(artifact.finishedUtc).getTime() - new Date(artifact.startedUtc).getTime()) / 1000;
  return Number.isFinite(seconds) && seconds >= 0 ? seconds : null;
}

function csvCell(value: string): string {
  const guarded = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
  return /[",\r\n]/.test(guarded) ? `"${guarded.replaceAll('"', '""')}"` : guarded;
}

export const catalogCsvHeader: readonly string[] = ['id', 'takenUtc', 'finishedUtc', 'database', 'kind', 'sizeBytes', 'storedBytes', 'state', 'copies', 'keyId', 'sha256'];

export function catalogCsv(artifacts: readonly Artifact[]): string {
  const lines = [catalogCsvHeader.join(',')];
  for (const artifact of artifacts) {
    lines.push(
      [
        artifact.id,
        formatUtc(artifact.startedUtc),
        formatUtc(artifact.finishedUtc),
        artifact.unit,
        artifact.backupKind,
        String(artifact.plaintextSize),
        String(storedBytes(artifact.copies) ?? ''),
        artifactCondition(artifact.copies),
        artifact.copies.map((copy) => `${copy.targetId}:${copy.state}`).join(' '),
        artifact.keyId ?? '',
        artifact.plaintextSha256 ?? ''
      ]
        .map(csvCell)
        .join(',')
    );
  }
  return lines.join('\r\n') + '\r\n';
}
