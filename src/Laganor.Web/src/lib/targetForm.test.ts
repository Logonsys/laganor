import { describe, expect, it } from 'vitest';
import { folderKind, s3Kind } from '../components/target/fixtures';
import type { TargetDraft } from './api/types';
import {
  daysInRange,
  deriveTargetIdentifier,
  emptyTargetForm,
  isTargetDirty,
  isVisible,
  megabytes,
  retentionWaitsForLock,
  retryChoiceOf,
  snapshotTarget,
  targetFormFromDraft,
  toTargetRequest,
  validTime,
  withKind
} from './targetForm';

describe('target form', () => {
  it('starts from the design defaults of the chosen kind', () => {
    const form = emptyTargetForm(s3Kind);
    expect(form.kind).toBe('s3');
    expect(form.values).toEqual({ endpoint: '', region: 'us-east-1', bucket: '', verifyTls: true, forcePathStyle: false });
    expect(form.lockOn).toBe(false);
    expect(form.lockMode).toBe('compliance');
    expect(form.lockDays).toBe('30');
    expect(form.parallel).toBe('4');
    expect([form.keepDaily, form.keepWeekly, form.keepMonthly, form.keepYearly]).toEqual(['7', '5', '12', '0']);
    expect(form.days).toEqual(['monday', 'tuesday', 'wednesday', 'thursday', 'friday']);
    expect(form.retry).toBe('retry-5');
  });

  it('builds a request with settings, the lock, the transfer and only typed secrets', () => {
    const form = {
      ...emptyTargetForm(s3Kind),
      name: ' Offsite S3 ',
      values: { endpoint: '', region: 'eu-central-1', bucket: 'corp-laganor-offsite', verifyTls: true, forcePathStyle: false },
      secrets: { 'secret-access-key': 'xyz' },
      lockOn: true,
      lockMode: 'governance',
      lockDays: '90',
      limitOn: true,
      limitMegabytes: '40',
      parallel: '8',
      storageClass: 'STANDARD_IA',
      retry: 'retry-3' as const
    };
    const request = toTargetRequest(form, s3Kind);
    expect(request.settings).toEqual({
      region: 'eu-central-1',
      bucket: 'corp-laganor-offsite',
      verifyTls: true,
      forcePathStyle: false,
      objectLockMode: 'governance',
      objectLockDays: 90,
      uploadConcurrency: 8,
      storageClass: 'STANDARD_IA'
    });
    expect(request.name).toBe('Offsite S3');
    expect(request.secrets).toEqual({ 'secret-access-key': 'xyz' });
    expect(request.bandwidthLimitBytesPerSecond).toBe(40_000_000);
    expect(request.bandwidthWindow).toEqual({ days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'], from: '08:00', to: '18:00' });
    expect(request.retry).toEqual({ maxAttempts: 4, initialDelaySeconds: 2, maxDelaySeconds: 60 });
    expect(request.retention).toEqual({ days: 30, keepLastPerUnit: 1 });
    expect(toTargetRequest({ ...form, retentionMode: 'tiers' }, s3Kind).retention).toEqual({ keepDaily: 7, keepPerDay: 1, keepWeekly: 5, keepMonthly: 12, keepYearly: 0 });
    expect(snapshotTarget({ ...request, secrets: null })).not.toContain('xyz');
  });

  it('leaves out the lock, the limit and empty secrets when they are off', () => {
    const request = toTargetRequest({ ...emptyTargetForm(s3Kind), secrets: { 'secret-access-key': '' } }, s3Kind);
    expect(request.secrets).toBeUndefined();
    expect(request.settings).not.toHaveProperty('objectLockMode');
    expect(request.bandwidthLimitBytesPerSecond).toBeNull();
    expect(request.bandwidthWindow).toBeNull();
  });

  it('shows fields only for the choices they belong to', () => {
    expect(isVisible({ visibleWhen: 'authentication=sas' }, { authentication: 'sas' })).toBe(true);
    expect(isVisible({ visibleWhen: 'authentication=client-secret|workload-identity' }, { authentication: 'shared-key' })).toBe(false);
    expect(isVisible({ visibleWhen: null }, {})).toBe(true);
  });

  it('derives the identifier from the name and avoids taken ones', () => {
    expect(deriveTargetIdentifier('Offsite S3', [])).toBe('offsite-s3');
    expect(deriveTargetIdentifier('Offsite S3', ['offsite-s3'])).toBe('offsite-s3-2');
    expect(deriveTargetIdentifier('', [])).toBe('target');
    expect(deriveTargetIdentifier('Ar\u015fiv \u015eirket', [])).toBe('arsiv-sirket');
  });

  it('knows when a short rule waits for a longer lock', () => {
    const form = { ...emptyTargetForm(s3Kind), lockOn: true, lockDays: '30' };
    expect(retentionWaitsForLock(form)).toBe(false);
    expect(retentionWaitsForLock({ ...form, keepDays: '14' })).toBe(true);
    expect(retentionWaitsForLock({ ...form, retentionMode: 'tiers' })).toBe(true);
    expect(retentionWaitsForLock({ ...form, retentionMode: 'tiers', keepDaily: '45' })).toBe(false);
    expect(retentionWaitsForLock({ ...form, keepDays: '14', lockOn: false })).toBe(false);
  });

  it('parses limits, times and day ranges', () => {
    expect(megabytes('40')).toBe(40);
    expect(megabytes('2,5')).toBe(2.5);
    expect(megabytes('0')).toBeNull();
    expect(megabytes('x')).toBeNull();
    expect(validTime('08:00')).toBe(true);
    expect(validTime('8:05')).toBe(true);
    expect(validTime('24:00')).toBe(false);
    expect(daysInRange(['monday', 'tuesday', 'wednesday', 'thursday', 'friday'])).toEqual({ first: 'monday', last: 'friday' });
    expect(daysInRange(['monday', 'wednesday'])).toBeNull();
  });

  it('notices typed data but not a different kind alone', () => {
    const initial = emptyTargetForm(s3Kind);
    expect(isTargetDirty(withKind(initial, folderKind), initial)).toBe(false);
    expect(isTargetDirty({ ...initial, name: 'x' }, initial)).toBe(true);
    expect(isTargetDirty({ ...initial, secrets: { 'secret-access-key': 'x' } }, initial)).toBe(true);
    expect(isTargetDirty({ ...initial, keepDaily: '3' }, initial)).toBe(true);
  });
});

describe('editing a saved target', () => {
  const saved = {
    id: 'draft-1',
    kind: 's3',
    name: 'Offsite S3',
    effectiveId: 'offsite-s3',
    settings: { endpoint: 'https:x', bucket: 'backups', verifyTls: false, objectLockMode: 'governance', objectLockDays: 90, uploadConcurrency: 8, storageClass: 'STANDARD_IA' },
    secrets: [{ name: 'secret-access-key', set: false }],
    retention: { days: 0, keepLastPerUnit: 0, keepDaily: 14, keepWeekly: 4, keepMonthly: null, keepYearly: 1 },
    bandwidthLimitBytesPerSecond: 25_000_000,
    bandwidthWindow: { days: ['saturday', 'sunday'], from: '22:00:00', to: '06:00:00' },
    retry: { maxAttempts: 4, initialDelaySeconds: 2, maxDelaySeconds: 60 },
    editsTargetId: 'offsite-s3',
    storedSecrets: ['secret-access-key']
  } as unknown as TargetDraft;

  it('shows every stored setting in the form the target was added with', () => {
    const form = targetFormFromDraft(saved, s3Kind);
    expect([form.kind, form.name, form.identifier, form.identifierEdited]).toEqual(['s3', 'Offsite S3', 'offsite-s3', true]);
    expect(form.values).toEqual({ endpoint: 'https:x', region: '', bucket: 'backups', verifyTls: false, forcePathStyle: false });
    expect([form.lockOn, form.lockMode, form.lockDays]).toEqual([true, 'governance', '90']);
    expect([form.parallel, form.storageClass, form.retry]).toEqual(['8', 'STANDARD_IA', 'retry-3']);
    expect([form.limitOn, form.limitMegabytes, form.days, form.from, form.to]).toEqual([true, '25', ['saturday', 'sunday'], '22:00', '06:00']);
    expect([form.keepDaily, form.keepWeekly, form.keepMonthly, form.keepYearly]).toEqual(['14', '4', '0', '1']);
    expect(form.secrets).toEqual({});
  });

  it('sends back the same settings when nothing is changed, without any secret', () => {
    const request = toTargetRequest(targetFormFromDraft(saved, s3Kind), s3Kind);
    expect(request.settings).toEqual({ endpoint: 'https:x', bucket: 'backups', verifyTls: false, forcePathStyle: false, objectLockMode: 'governance', objectLockDays: 90, uploadConcurrency: 8, storageClass: 'STANDARD_IA' });
    expect(request.secrets).toBeUndefined();
    expect(request.id).toBe('offsite-s3');
    expect(request.bandwidthLimitBytesPerSecond).toBe(25_000_000);
  });

  it('leaves the lock off and limits off when the target had none', () => {
    const form = targetFormFromDraft({ ...saved, settings: { root: 'D:/backups' }, bandwidthLimitBytesPerSecond: null, bandwidthWindow: null, kind: 'filesystem' } as unknown as TargetDraft, folderKind);
    expect([form.lockOn, form.limitOn, form.values.root, form.values.verifyReadBack]).toEqual([false, false, 'D:/backups', false]);
  });

  it('maps a retry count to the nearest choice the form offers', () => {
    expect([retryChoiceOf(6), retryChoiceOf(4), retryChoiceOf(1), retryChoiceOf(9)]).toEqual(['retry-5', 'retry-3', 'none', 'retry-5']);
  });
});
