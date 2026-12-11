import { describe, expect, it } from 'vitest';
import { ApiError } from './api/client';
import type { SetupProgress } from './api/types';
import {
  backTarget,
  compactDocument,
  continueTarget,
  crc16,
  currentStep,
  isReachable,
  parseStepParameter,
  resolveStep,
  firstIssueField,
  groupText,
  issuesFromError,
  leakState,
  offsetLabel,
  openStepsSummary,
  otpauthUri,
  passwordLength,
  passwordText,
  sheetRows,
  validateAdministrator,
  validatePassphrase,
  wizardSteps
} from './setup';

const t = (key: string, params?: Record<string, string | number>): string =>
  params === undefined ? key : `${key}(${Object.entries(params).map(([name, value]) => `${name}=${value}`).join(',')})`;
const plural = (key: string, count: number): string => `${key}#${count}`;

function progress(states: string[], extra: Partial<SetupProgress> = {}): SetupProgress {
  return {
    finished: false,
    finishedUtc: null,
    finishedBy: null,
    administrator: 'admin',
    authenticatorRequested: false,
    timeZone: 'UTC',
    timeZoneSaved: false,
    machineTimeZone: 'Europe/Istanbul',
    keyId: null,
    keyOrigin: null,
    escrowExported: false,
    escrowConfirmed: false,
    escrowSkipped: false,
    networkConfirmed: false,
    consoleUrl: ['https:', '', 'localhost:8443'].join('/'),
    steps: states.map((state, index) => ({ number: index + 1, name: `s${index + 1}`, state })),
    openSteps: [],
    canFinish: false,
    version: 1,
    ...extra
  };
}

describe('wizard step states', () => {
  it('starts with the token open and everything else not started', () => {
    const steps = wizardSteps(null, false);
    expect(steps.map((step) => step.state)).toEqual(['open', 'not-started', 'not-started', 'not-started', 'not-started', 'not-started', 'not-started']);
    expect(currentStep(steps)).toBe(1);
  });

  it('opens the administrator once the token is accepted', () => {
    const steps = wizardSteps(null, true);
    expect(steps.slice(0, 3).map((step) => step.state)).toEqual(['done', 'open', 'not-started']);
    expect(currentStep(steps)).toBe(2);
  });

  it('follows the server once the administrator exists and resumes at the first open step', () => {
    const steps = wizardSteps(progress(['done', 'done', 'done', 'done', 'open', 'not-started', 'not-started']), false);
    expect(steps.map((step) => step.state)).toEqual(['done', 'done', 'done', 'done', 'open', 'not-started', 'not-started']);
    expect(currentStep(steps)).toBe(5);
    expect(steps.map((step) => step.key)).toEqual(['token', 'administrator', 'language-and-time', 'key', 'escrow', 'network', 'finish']);
  });

  it('treats unknown states as not started and points at finish when nothing is open', () => {
    const steps = wizardSteps(progress(['done', 'done', 'weird', 'done', 'done', 'done', 'done']), false);
    expect(steps[2]?.state).toBe('not-started');
    expect(currentStep(wizardSteps(progress(['done', 'done', 'done', 'done', 'done', 'done', 'done']), false))).toBe(7);
  });

  it('reaches done steps and the first open step, never the steps after it', () => {
    const steps = wizardSteps(progress(['done', 'done', 'done', 'open', 'not-started', 'not-started', 'not-started']), false);
    expect([1, 2, 3, 4, 5, 6, 7].map((number) => isReachable(steps, number))).toEqual([true, true, true, true, false, false, false]);
    expect(isReachable(steps, 0)).toBe(false);
    expect(isReachable(steps, 8)).toBe(false);
    const beforeToken = wizardSteps(null, false);
    expect([1, 2].map((number) => isReachable(beforeToken, number))).toEqual([true, false]);
  });

  it('shows the requested step when it is reachable and the first open step otherwise', () => {
    const steps = wizardSteps(progress(['done', 'done', 'done', 'done', 'open', 'not-started', 'not-started']), false);
    expect(resolveStep(steps, null)).toBe(5);
    expect(resolveStep(steps, 2)).toBe(2);
    expect(resolveStep(steps, 5)).toBe(5);
    expect(resolveStep(steps, 6)).toBe(5);
    expect(resolveStep(wizardSteps(null, true), 3)).toBe(2);
  });

  it('reads the step from the query string', () => {
    expect(parseStepParameter('?step=3')).toBe(3);
    expect(parseStepParameter('?step=7')).toBe(7);
    expect(parseStepParameter('')).toBeNull();
    expect(parseStepParameter('?step=0')).toBeNull();
    expect(parseStepParameter('?step=8')).toBeNull();
    expect(parseStepParameter('?step=2a')).toBeNull();
    expect(parseStepParameter('?step=-1')).toBeNull();
  });

  it('continues to the next reachable step and goes back to the previous one', () => {
    const steps = wizardSteps(progress(['done', 'done', 'done', 'done', 'open', 'not-started', 'not-started']), false);
    expect(continueTarget(steps, 4)).toBe(5);
    expect(continueTarget(steps, 1)).toBe(2);
    expect(continueTarget(steps, 7)).toBeNull();
    expect(backTarget(steps, 5)).toBe(4);
    expect(backTarget(steps, 1)).toBeNull();
    const gap = wizardSteps(progress(['done', 'done', 'open', 'done', 'not-started', 'not-started', 'not-started']), false);
    expect(continueTarget(gap, 4)).toBe(3);
    expect(backTarget(gap, 4)).toBe(3);
    expect(continueTarget(wizardSteps(null, true), 1)).toBe(2);
    expect(continueTarget(wizardSteps(null, false), 1)).toBe(2);
    expect(continueTarget(steps, 5)).toBe(6);
  });

  it('summarises the open steps for the finish box', () => {
    expect(openStepsSummary([], t)).toBe('wizard.finish.ready');
    expect(openStepsSummary([5], t)).toBe('wizard.finish.openOne(step=5)');
    expect(openStepsSummary([3, 5, 6], t)).toBe('wizard.finish.openMany(steps=3, 5,last=6)');
  });
});

describe('administrator validation', () => {
  const valid = { userName: 'admin', displayName: 'First administrator', password: 'e2e-admin-password-1', passwordAgain: 'e2e-admin-password-1' };

  it('accepts a complete form', () => {
    expect(validateAdministrator(valid, true, false, t)).toEqual([]);
  });

  it('reports every problem with its field in form order', () => {
    const issues = validateAdministrator({ userName: 'bad name', displayName: '', password: 'short', passwordAgain: 'other' }, false, false, t);
    expect(issues.map((issue) => issue.field)).toEqual(['token', 'userName', 'password', 'passwordAgain']);
    expect(firstIssueField(issues, ['userName', 'token'])).toBe('userName');
  });

  it('refuses a leaked password and empty or overlong user names', () => {
    expect(validateAdministrator(valid, true, true, t).map((issue) => issue.text)).toEqual(['wizard.admin.leaked']);
    expect(validateAdministrator({ ...valid, userName: '' }, true, false, t)[0]?.text).toBe('wizard.admin.userNameRequired');
    expect(validateAdministrator({ ...valid, userName: 'a'.repeat(65) }, true, false, t)[0]?.text).toBe('wizard.admin.userNameInvalid');
    expect(validateAdministrator({ ...valid, userName: 'g\u00fcl.\u015fen@corp' }, true, false, t)).toEqual([]);
  });

  it('counts characters after normalisation', () => {
    expect(passwordLength('abc')).toBe(3);
    expect(passwordLength('\uff41\uff42')).toBe(2);
    expect(passwordLength('\u{1f511}x')).toBe(2);
  });

  it('describes the password as designed', () => {
    const password = 'x'.repeat(20);
    expect(leakState('short', null, false, true)).toBe('too-short');
    expect(leakState(password, null, false, false)).toBe('needs-token');
    expect(leakState(password, null, true, true)).toBe('checking');
    expect(leakState(password, { length: 20, minLength: 12, code: null, compromised: false }, false, true)).toBe('clean');
    expect(leakState(password, { length: 20, minLength: 12, code: 'identity.password-compromised', compromised: true }, false, true)).toBe('leaked');
    expect(passwordText(password, 'clean', t, plural)).toBe('wizard.admin.length#20 wizard.admin.minimum(count=12) wizard.admin.notLeaked');
    expect(passwordText('short', 'too-short', t, plural)).toBe('wizard.admin.length#5 wizard.admin.minimum(count=12)');
  });
});

describe('escrow and errors', () => {
  it('validates the passphrase twice', () => {
    expect(validatePassphrase('long enough phrase', 'long enough phrase', t)).toEqual([]);
    expect(validatePassphrase('short', 'other', t).map((issue) => issue.field)).toEqual(['passphrase', 'passphraseAgain']);
  });

  it('maps API field errors to form fields', () => {
    const error = new ApiError(400, 'api.validation-failed', 'Invalid', [
      { field: 'newPassword', code: 'identity.password-compromised', message: 'Leaked' },
      { field: 'userName', code: 'identity.user-name-invalid', message: 'Bad name' }
    ]);
    expect(issuesFromError(error, { newPassword: 'password' })).toEqual([
      { field: 'password', text: 'Leaked' },
      { field: 'userName', text: 'Bad name' }
    ]);
    expect(issuesFromError(new Error('x'))).toEqual([]);
  });
});

describe('authenticator and recovery sheet helpers', () => {
  it('builds the otpauth URI from parts', () => {
    const uri = otpauthUri({ secret: 'GEZDGNBVGY3TQOJQ', issuer: 'Laganor', accountName: 'admin@backup-01', digits: 6, periodSeconds: 30, algorithm: 'SHA1' });
    expect(uri).toBe(['otpauth:', '', 'totp/Laganor%3Aadmin%40backup-01?secret=GEZDGNBVGY3TQOJQ&issuer=Laganor&algorithm=SHA1&digits=6&period=30'].join('/'));
  });

  it('groups secrets in fours', () => {
    expect(groupText('GEZDGNBVGY3TQOJQ')).toBe('GEZD GNBV GY3T QOJQ');
    expect(groupText('ABCDEF')).toBe('ABCD EF');
  });

  it('computes CRC-16/CCITT-FALSE', () => {
    expect(crc16('123456789')).toBe(0x29b1);
    expect(crc16('')).toBe(0xffff);
  });

  it('splits the escrow document into checked rows', () => {
    const document = compactDocument('{\n  "format": "laganor-key-escrow",\n  "version": 1\n}');
    expect(document).toBe('{"format":"laganor-key-escrow","version":1}');
    const rows = sheetRows(document, 16, 4);
    expect(rows.map((row) => row.groups.join(''))).toEqual(['{"format":"lagan', 'or-key-escrow","', 'version":1}']);
    expect(rows[0]?.groups).toEqual(['{"fo', 'rmat', '":"l', 'agan'].map((_, index) => document.slice(index * 4, index * 4 + 4)));
    expect(rows.map((row) => row.checksum)).toEqual(rows.map((row) => crc16(row.groups.join('')).toString(16).toUpperCase().padStart(4, '0')));
    expect(rows.map((row) => row.number)).toEqual([1, 2, 3]);
  });

  it('formats offsets like the design', () => {
    expect(offsetLabel(180)).toBe('UTC+03:00');
    expect(offsetLabel(0)).toBe('UTC+00:00');
    expect(offsetLabel(-210)).toBe('UTC-03:30');
  });
});
