import type { Recovery, RecoverySecret, StorageKind } from './api/types';
import type { Route } from './router.svelte';

export type RecoveryStepId = 'key' | 'configuration' | 'secrets' | 'catalog';

export type RecoveryStepState = 'done' | 'open' | 'later';

export interface RecoveryStep {
  id: RecoveryStepId;
  state: RecoveryStepState;
}

export const recoveryStepIds: readonly RecoveryStepId[] = ['key', 'configuration', 'secrets', 'catalog'];

export function missingSecrets(recovery: Recovery): RecoverySecret[] {
  return recovery.secrets.filter((secret) => !secret.present);
}

export function catalogRecovered(recovery: Recovery): boolean {
  return recovery.targets.some((target) => target.copies > 0);
}

function stepDone(recovery: Recovery, id: RecoveryStepId): boolean {
  switch (id) {
    case 'key':
      return recovery.activeKey;
    case 'configuration':
      return !recovery.configurationEmpty;
    case 'secrets':
      return !recovery.configurationEmpty && missingSecrets(recovery).length === 0;
    case 'catalog':
      return catalogRecovered(recovery);
  }
}

export function recoverySteps(recovery: Recovery): RecoveryStep[] {
  let openSeen = false;
  return recoveryStepIds.map((id) => {
    if (stepDone(recovery, id)) {
      return { id, state: 'done' };
    }
    if (openSeen) {
      return { id, state: 'later' };
    }
    openSeen = true;
    return { id, state: 'open' };
  });
}

export function currentStep(steps: readonly RecoveryStep[]): RecoveryStepId | null {
  return steps.find((step) => step.state === 'open')?.id ?? null;
}

export function ownerRoute(secret: RecoverySecret): Route {
  switch (secret.ownerType) {
    case 'source':
      return { name: 'source', id: secret.ownerId };
    case 'storage-target':
      return { name: 'target', id: secret.ownerId };
    case 'secret-source':
      return { name: 'secret-sources' };
    case 'sso':
      return { name: 'users', tab: 'sso' };
    default:
      return { name: 'notifications' };
  }
}

export function secretLabel(
  secret: RecoverySecret,
  storageKinds: readonly StorageKind[],
  t: (key: string) => string,
  known: (key: string) => boolean
): string {
  if (secret.ownerType === 'source') {
    return t('recovery.secrets.databasePassword');
  }
  if (secret.ownerType === 'storage-target') {
    const field = storageKinds.find((kind) => kind.kind === secret.ownerKind)?.description.fields.find((candidate) => candidate.name === secret.field);
    return field?.label ?? secret.field;
  }
  if (secret.ownerType === 'sso') {
    return t('sso.connect.secret');
  }
  if (secret.ownerType === 'secret-source') {
    const sourceKey = `secretSources.field.${secret.field}`;
    return known(sourceKey) ? t(sourceKey) : secret.field;
  }
  const key = `notify.field.${secret.ownerKind}.${secret.field}`;
  return known(key) ? t(key) : secret.field;
}

export interface SecretUpdate {
  path: string;
  body: Record<string, unknown>;
}

export function secretUpdate(secret: RecoverySecret, value: string): SecretUpdate {
  const id = encodeURIComponent(secret.ownerId);
  switch (secret.ownerType) {
    case 'source':
      return { path: `/sources/${id}`, body: { password: value } };
    case 'storage-target':
      return { path: `/storage-targets/${id}`, body: { secrets: { [secret.field]: value } } };
    case 'secret-source':
      return { path: `/secret-sources/${id}`, body: { secrets: { [secret.field]: value } } };
    case 'sso':
      return { path: '/settings/sso', body: { secrets: { [secret.field]: value } } };
    default:
      return { path: `/notification-channels/${id}`, body: { secrets: { [secret.field]: value } } };
  }
}

export function secretIsMultiline(secret: RecoverySecret, storageKinds: readonly StorageKind[]): boolean {
  if (secret.ownerType === 'secret-source') {
    return secret.ownerKind === 'google-secret-manager';
  }
  return (
    secret.ownerType === 'storage-target' &&
    storageKinds.find((kind) => kind.kind === secret.ownerKind)?.description.fields.find((field) => field.name === secret.field)?.kind === 'secret-text'
  );
}

export const secretKey = (secret: RecoverySecret): string => `${secret.ownerType}/${secret.ownerId}/${secret.field}`;
