import type { Engine, StorageKind } from './api/types';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export function engineName(id: string, engines: readonly Engine[] | null | undefined): string {
  return engines?.find((engine) => engine.id === id)?.displayName ?? id;
}

export function storageKindName(kind: string, kinds: readonly StorageKind[] | null | undefined): string {
  return kinds?.find((item) => item.kind === kind)?.description.displayName ?? kind;
}

export const untrackedReasons: readonly string[] = [
  'overview.not-scheduled',
  'overview.never-succeeded',
  'overview.not-supported-by-engine',
  'overview.too-expensive',
  'overview.not-tracked'
];

export function untrackedReason(reason: string, t: Translate): string {
  return untrackedReasons.includes(reason) ? t(reason) : reason;
}
