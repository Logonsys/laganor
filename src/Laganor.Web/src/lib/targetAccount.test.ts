import { describe, expect, it } from 'vitest';
import type { StorageField } from './api/types';
import { fieldsBeforeAccount, missingFields } from './targetAccount';
import type { TargetForm } from './targetForm';

function field(name: string, kind: StorageField['kind'], extra: Partial<StorageField> = {}): StorageField {
  return { name, kind, label: name, hint: null, required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: kind === 'secret' || kind === 'secret-text', ...extra } as StorageField;
}

function form(values: Record<string, string>, secrets: Record<string, string> = {}): TargetForm {
  return { kind: 'google-drive', values, secrets, choices: {} } as unknown as TargetForm;
}

const fields = [field('account', 'choice'), field('clientId', 'text'), field('client-secret', 'secret'), field('authorizedAccount', 'authorization', { required: false }), field('folder', 'path')];

describe('connecting an account', () => {
  it('waits for the fields above the account and names the empty ones', () => {
    const before = fieldsBeforeAccount(fields);
    expect(before.map((item) => item.name)).toEqual(['account', 'clientId', 'client-secret']);
    expect(missingFields(before, form({ clientId: ' ' }), () => false).map((item) => item.name)).toEqual(['clientId', 'client-secret']);
    expect(missingFields(before, form({ clientId: 'c' }, { 'client-secret': 's' }), () => false)).toEqual([]);
    expect(missingFields(before, form({ clientId: 'c' }), (name) => name === 'client-secret')).toEqual([]);
    expect(fieldsBeforeAccount([field('root', 'path')])).toEqual([]);
  });

  it('does not ask for a host key on the connection step, because the test step confirms it', () => {
    const sftp = [field('host', 'text'), field('hostKeyFingerprint', 'host-key')];
    expect(missingFields(sftp, form({ host: 'nas' }), () => false)).toEqual([]);
  });
});
