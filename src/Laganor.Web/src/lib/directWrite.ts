import type { Source, StorageTarget } from './api/types';

export type DirectWriteStep = 'risks' | 'target' | 'confirm';

export type DirectWriteBlocker = 'risks' | 'target' | 'confirmation' | 'busy';

export const directWriteRisks = ['unencrypted', 'key', 'single', 'unchecked', 'credential', 'lock'] as const;

export function directWriteCandidates(source: Pick<Source, 'storageTargets'>, targets: readonly Pick<StorageTarget, 'id' | 'name' | 'enabled' | 'databaseServerCanWrite'>[]): { id: string; name: string }[] {
  const onSource = source.storageTargets.length === 0 ? targets : targets.filter((target) => source.storageTargets.includes(target.id));
  return onSource.filter((target) => target.databaseServerCanWrite === true && target.enabled).map((target) => ({ id: target.id, name: target.name }));
}

export function directWriteBlocker(accepted: readonly string[], targetId: string, confirmation: string, sourceName: string, busy: boolean): DirectWriteBlocker | null {
  if (busy) {
    return 'busy';
  }
  if (!directWriteRisks.every((risk) => accepted.includes(risk))) {
    return 'risks';
  }
  if (targetId === '') {
    return 'target';
  }
  return confirmation === sourceName ? null : 'confirmation';
}
