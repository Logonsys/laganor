import { describe, expect, it } from 'vitest';
import type { Recovery, RecoverySecret, StorageKind } from './api/types';
import { currentStep, missingSecrets, ownerRoute, recoverySteps, secretIsMultiline, secretLabel, secretUpdate } from './recovery';

function recovery(overrides: Partial<Recovery> = {}): Recovery {
  return { activeKey: true, keys: 1, configurationEmpty: false, sources: 1, secrets: [], targets: [{ id: 'nas', name: 'NAS', kind: 'filesystem', enabled: true, copies: 4 }], ...overrides };
}

const password: RecoverySecret = { ownerType: 'source', ownerId: 'erp', ownerName: 'ERP', ownerKind: 'sqlserver', field: 'password', present: false };
const access: RecoverySecret = { ownerType: 'storage-target', ownerId: 'cloud', ownerName: 'Cloud', ownerKind: 's3', field: 'secretAccessKey', present: true };
const bearer: RecoverySecret = { ownerType: 'notification-channel', ownerId: 'hook', ownerName: 'Hook', ownerKind: 'webhook', field: 'bearertoken', present: false };

const states = (value: Recovery) => recoverySteps(value).map((step) => `${step.id}:${step.state}`);

describe('recovery steps', () => {
  it('reports a complete installation as done in every step', () => {
    expect(states(recovery())).toEqual(['key:done', 'configuration:done', 'secrets:done', 'catalog:done']);
    expect(currentStep(recoverySteps(recovery()))).toBeNull();
  });

  it('starts a clean installation at the key and keeps the later steps waiting', () => {
    const clean = recovery({ activeKey: false, keys: 0, configurationEmpty: true, sources: 0, targets: [] });
    expect(states(clean)).toEqual(['key:open', 'configuration:later', 'secrets:later', 'catalog:later']);
    expect(currentStep(recoverySteps(clean))).toBe('key');
  });

  it('never calls the secrets step done before a configuration exists', () => {
    expect(states(recovery({ configurationEmpty: true, sources: 0, targets: [] }))).toEqual(['key:done', 'configuration:open', 'secrets:later', 'catalog:later']);
  });

  it('asks for missing secrets before the catalog is rebuilt', () => {
    const imported = recovery({ secrets: [password, access], targets: [{ id: 'cloud', name: 'Cloud', kind: 's3', enabled: true, copies: 0 }] });
    expect(states(imported)).toEqual(['key:done', 'configuration:done', 'secrets:open', 'catalog:later']);
    expect(missingSecrets(imported)).toEqual([password]);
  });

  it('keeps the catalog step open while no target has a copy, also without targets', () => {
    expect(states(recovery({ targets: [{ id: 'cloud', name: 'Cloud', kind: 's3', enabled: true, copies: 0 }] }))).toEqual(['key:done', 'configuration:done', 'secrets:done', 'catalog:open']);
    expect(states(recovery({ targets: [] }))).toEqual(['key:done', 'configuration:done', 'secrets:done', 'catalog:open']);
  });

  it('shows a step that is already done after the open one as done', () => {
    expect(states(recovery({ activeKey: false, keys: 0 }))).toEqual(['key:open', 'configuration:done', 'secrets:done', 'catalog:done']);
  });
});

describe('secrets to enter', () => {
  const kinds = [{ kind: 's3', description: { fields: [{ name: 'secretAccessKey', label: 'Secret access key' }] } }] as unknown as StorageKind[];
  const t = (key: string) => `T:${key}`;

  it('links each secret to the page where it is entered', () => {
    expect(ownerRoute(password)).toEqual({ name: 'source', id: 'erp' });
    expect(ownerRoute(access)).toEqual({ name: 'target', id: 'cloud' });
    expect(ownerRoute(bearer)).toEqual({ name: 'notifications' });
  });

  it('labels a secret with the field name the owner page uses', () => {
    expect(secretLabel(password, kinds, t, () => true)).toBe('T:recovery.secrets.databasePassword');
    expect(secretLabel(access, kinds, t, () => true)).toBe('Secret access key');
    expect(secretLabel({ ...access, ownerKind: 'sftp' }, kinds, t, () => true)).toBe('secretAccessKey');
    expect(secretLabel(bearer, kinds, t, (key) => key === 'notify.field.webhook.bearertoken')).toBe('T:notify.field.webhook.bearertoken');
    expect(secretLabel({ ...bearer, field: 'other' }, kinds, t, () => false)).toBe('other');
  });
});

describe('saving a secret', () => {
  it('sends each value only to the update of its owner, under the field it belongs to', () => {
    expect(secretUpdate(password, 'pw')).toEqual({ path: '/sources/erp', body: { password: 'pw' } });
    expect(secretUpdate(access, 'key')).toEqual({ path: '/storage-targets/cloud', body: { secrets: { secretAccessKey: 'key' } } });
    expect(secretUpdate(bearer, 'tok')).toEqual({ path: '/notification-channels/hook', body: { secrets: { bearertoken: 'tok' } } });
    expect(secretUpdate({ ...password, ownerId: 'a b' }, 'x').path).toBe('/sources/a%20b');
  });

  it('asks for several lines only where the storage kind takes a key text', () => {
    const kinds = [{ kind: 'sftp', description: { fields: [{ name: 'privateKey', kind: 'secret-text' }, { name: 'password', kind: 'secret' }] } }] as unknown as StorageKind[];
    const key: RecoverySecret = { ownerType: 'storage-target', ownerId: 'files', ownerName: 'Files', ownerKind: 'sftp', field: 'privateKey', present: false };
    expect(secretIsMultiline(key, kinds)).toBe(true);
    expect(secretIsMultiline({ ...key, field: 'password' }, kinds)).toBe(false);
    expect(secretIsMultiline(password, kinds)).toBe(false);
  });
});
