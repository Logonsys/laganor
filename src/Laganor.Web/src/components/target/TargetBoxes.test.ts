import { fireEvent, render, screen } from '@testing-library/svelte';
import { tick } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PreflightCheck, TargetDraft } from '../../lib/api/types';
import { i18n } from '../../lib/i18n.svelte';
import { TargetDraftState } from '../../lib/targetDraft.svelte';
import { folderKind, s3Kind } from './fixtures';
import ChecksBox from './ChecksBox.svelte';
import ConnectionBox from './ConnectionBox.svelte';
import KindBox from './KindBox.svelte';
import ProtectionBox from './ProtectionBox.svelte';
import RetentionBox from './RetentionBox.svelte';
import TransferBox from './TransferBox.svelte';

const kinds = [folderKind, s3Kind];

function state(kind = s3Kind): TargetDraftState {
  const target = new TargetDraftState(() => kinds, i18n.t);
  target.start(kind);
  return target;
}

const check = (kind: string, status: string, name: string): PreflightCheck => ({
  kind,
  finding: `${kind}-finding`,
  severity: status === 'warning' ? 'warning' : 'information',
  status,
  message: '',
  fix: status === 'ok' ? null : 'Use a narrower key.',
  arguments: null,
  name,
  detail: `${name} detail`,
  technicalDetail: null
});

function draft(checks: PreflightCheck[], acknowledged: boolean, canEnable: boolean): TargetDraft {
  return {
    id: 'd1',
    kind: 's3',
    name: 'Offsite S3',
    requestedId: null,
    effectiveId: 'offsite-s3',
    idProblem: null,
    settings: {},
    secrets: [{ name: 'secret-access-key', set: true }],
    retention: null,
    bandwidthLimitBytesPerSecond: null,
    bandwidthWindow: null,
    retry: { maxAttempts: 6, initialDelaySeconds: 2, maxDelaySeconds: 60 },
    diagnostics: [],
    timeZone: 'Europe/Istanbul',
    revision: 2,
    expiresUtc: '2026-12-02T16:00:00Z',
    checks: { runUtc: '2026-12-02T15:02:18Z', current: true, failed: 0, warnings: 1, result: { ready: true, errors: 0, warnings: 1, checks } },
    acknowledged,
    acknowledgements: acknowledged ? [{ kind: 'storage.permissions', finding: 'storage.permissions-finding' }] : [],
    canEnable,
    enableBlockedBy: canEnable ? null : 'target-draft.checks-unacknowledged'
  };
}

beforeEach(() => i18n.setLanguage('en'));
afterEach(() => vi.unstubAllGlobals());

describe('add storage target boxes', () => {
  it('lists the kinds the server describes, in its order, and derives the identifier', async () => {
    const target = state();
    render(KindBox, { props: { target, kinds, existing: ['offsite-s3'] } });
    expect(screen.getAllByRole('radio').map((radio) => radio.closest('label')?.querySelector('.kind-name')?.textContent?.trim())).toEqual(['Folder or network share', 'S3 compatible']);
    await fireEvent.input(screen.getByLabelText('Name'), { target: { value: 'Offsite S3' } });
    expect((screen.getByLabelText('Identifier') as HTMLInputElement).value).toBe('offsite-s3-2');
    expect(screen.getByText('cannot be changed later')).toBeTruthy();
  });

  it('renders the connection fields of the kind with secrets kept out of view and switches for on/off settings', () => {
    const target = state();
    target.draft = draft([], false, false);
    const fields = render(ConnectionBox, { props: { target, part: 'fields' } });
    expect(screen.getByLabelText('Bucket')).toBeTruthy();
    const secret = screen.getByLabelText('Secret access key') as HTMLInputElement;
    expect(secret.type).toBe('password');
    expect(secret.placeholder).toBe('Kept in the vault; leave empty to keep it');
    expect(screen.getByText('Kept in the encrypted vault. It is never shown again and never written to a log or an export.')).toBeTruthy();
    expect(screen.getByRole('switch', { name: 'Verify the server certificate' })).toHaveProperty('checked', true);
    expect(screen.getByRole('switch', { name: 'Path-style addresses' })).toHaveProperty('checked', false);
    expect(screen.queryByRole('checkbox')).toBeNull();
    fields.unmount();
    render(ConnectionBox, { props: { target, part: 'test' } });
    expect(screen.getByText('Not tested yet.')).toBeTruthy();
  });

  it('shows the lock settings only after the lock is switched on and explains the effect', async () => {
    const target = state();
    render(ProtectionBox, { props: { target } });
    expect(screen.queryByLabelText('Locked for')).toBeNull();
    await fireEvent.click(screen.getByRole('switch', { name: 'Lock every backup written here (S3 Object Lock)' }));
    expect((screen.getByLabelText('Locked for') as HTMLSelectElement).value).toBe('30');
    expect(screen.getByText('Every backup is kept for at least 30 days, so retention never waits for the lock.')).toBeTruthy();
    expect(screen.getByText('Nobody can remove it.')).toBeTruthy();
    expect(screen.getByText('Locked backups are paid for until the lock ends, even if the source is removed.')).toBeTruthy();
  });

  it('says plainly when a kind cannot lock and what to do instead', () => {
    render(ProtectionBox, { props: { target: state(folderKind) } });
    expect(screen.getByText('A folder cannot lock backups.')).toBeTruthy();
    expect(screen.getByText('Use snapshots.')).toBeTruthy();
    expect(screen.queryByRole('switch')).toBeNull();
  });

  it('offers only what the kind has for parallel uploads and storage classes', async () => {
    const folder = render(TransferBox, { props: { target: state(folderKind) } });
    expect(screen.getByText('One stream; this kind does not split backups into parts.')).toBeTruthy();
    expect(screen.getByText('This kind has no storage classes.')).toBeTruthy();
    folder.unmount();
    const target = state();
    render(TransferBox, { props: { target } });
    expect(Array.from((screen.getByLabelText('Storage class') as HTMLSelectElement).options).map((option) => option.text)).toEqual(['Standard', 'Standard-IA']);
    expect(Array.from((screen.getByLabelText('Parallel uploads') as HTMLSelectElement).options).map((option) => option.text)).toEqual(['4 parts at a time', '1 part at a time', '8 parts at a time']);
    await fireEvent.click(screen.getByRole('switch', { name: 'Limit upload speed during working hours' }));
    expect(screen.getByText('Monday to Friday')).toBeTruthy();
    await fireEvent.click(screen.getByRole('button', { name: 'Fri' }));
    expect(target.form.days).toEqual(['monday', 'tuesday', 'wednesday', 'thursday']);
    expect(screen.getByText('Monday to Thursday')).toBeTruthy();
  });

  it('keeps every backup of the last days by default and says when a backup is deleted', async () => {
    const target = state();
    render(RetentionBox, { props: { target } });
    expect((screen.getByLabelText('Days') as HTMLInputElement).value).toBe('30');
    expect(screen.getByText('every backup of the last 30 days')).toBeTruthy();
    expect(screen.getByText('A backup is deleted 30 days after it was taken.')).toBeTruthy();
    await fireEvent.input(screen.getByLabelText('Days'), { target: { value: '0' } });
    expect(screen.getAllByText('Enter a number from 1 to 3650.').length).toBeGreaterThan(0);
    expect(target.form.keepDays).toBe('0');
  });

  it('explains every calendar number from its value and how far back the rows reach', async () => {
    const target = state();
    render(RetentionBox, { props: { target } });
    await fireEvent.click(screen.getByRole('radio', { name: 'Thin out by calendar' }));
    expect(screen.getByText('A backup stays if it matches one of the rows; all others are deleted.')).toBeTruthy();
    expect(screen.getByText('newest backup of each of the last 7 days')).toBeTruthy();
    expect(screen.getByText('first backup of each of the last 5 weeks')).toBeTruthy();
    expect(screen.getByText('first backup of each of the last 12 months')).toBeTruthy();
    expect(screen.getByText('none')).toBeTruthy();
    expect(screen.getByText('At most 24 restore points per database; the oldest about 12 months ago.')).toBeTruthy();
    await fireEvent.input(screen.getByLabelText('Keep yearly'), { target: { value: '1' } });
    expect(screen.getByText('first backup of this year')).toBeTruthy();
    expect(screen.getByText('Differential and log backups stay as long as the full backup they depend on. The newest successful backup of every database is never deleted.')).toBeTruthy();
  });

  it('shows the warning with the switch to acknowledge it and a link to check again', () => {
    const target = state();
    target.draft = draft([check('storage.endpoint', 'ok', 'Endpoint'), check('storage.permissions', 'warning', 'Access is not broader than needed')], false, false);
    render(ChecksBox, { props: { target } });
    expect(screen.getByRole('row', { name: /Access is not broader than needed/ }).textContent).toContain('Warning');
    expect(screen.getByRole('switch', { name: 'I have read the warning and want to continue with this target' })).toHaveProperty('checked', false);
    expect(screen.getByRole('button', { name: 'Check again' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save and enable' })).toBeNull();
    expect(screen.getByText(/run 15:02:18/)).toBeTruthy();
  });

  it('shows an acknowledged warning as acknowledged', () => {
    const target = state();
    target.draft = draft([check('storage.permissions', 'warning', 'Access is not broader than needed')], true, true);
    render(ChecksBox, { props: { target } });
    expect(screen.getByRole('switch', { name: 'I have read the warning and want to continue with this target' })).toHaveProperty('checked', true);
  });

  it('starts the account connection once even when the button is pressed again while the provider page loads', async () => {
    const accountKind = {
      ...s3Kind,
      kind: 'oauth-kind',
      description: {
        ...s3Kind.description,
        displayName: 'Cloud Drive',
        fields: [
          { name: 'clientId', kind: 'text', label: 'Client ID', hint: null, required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
          { name: 'authorizedAccount', kind: 'authorization', label: 'Account', hint: null, required: false, default: null, choices: [], monospace: false, advanced: false, visibleWhen: null, secret: false }
        ]
      }
    } as typeof s3Kind;
    const target = new TargetDraftState(() => [accountKind], (key) => key);
    target.start(accountKind);
    target.form = { ...target.form, name: 'Drive', values: { ...target.form.values, clientId: 'client-1' } };
    const saved = { ...draft([], false, false), kind: 'oauth-kind', settings: { clientId: 'client-1' }, authorization: { redirectUri: 'x', connected: false } };
    let authorizations = 0;
    vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith('/authorization')) {
        authorizations++;
        await new Promise((resolve) => setTimeout(resolve, 20));
        return new Response(JSON.stringify({ authorizationUrl: ['https:', '', 'provider.test', 'authorize'].join('/') }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response(JSON.stringify(saved), { status: init?.method === 'POST' ? 201 : 200, headers: { 'Content-Type': 'application/json' } });
    });
    const visited: string[] = [];

    await Promise.all([target.connectAccount((url) => visited.push(url)), target.connectAccount((url) => visited.push(url))]);
    await target.connectAccount((url) => visited.push(url));

    expect(visited).toEqual([['https:', '', 'provider.test', 'authorize'].join('/')]);
    expect(authorizations).toBe(1);
    expect(target.redirecting).toBe(true);
    render(ConnectionBox, { props: { target, part: 'account' } });
    expect(screen.getByRole('button', { name: 'Connect the Cloud Drive account' })).toHaveProperty('disabled', true);
    expect(screen.getByText("Opening the provider's sign-in...")).toBeTruthy();
  });

  it('explains where the redirect address comes from and warns about an address the provider refuses', () => {
    const accountKind = {
      ...s3Kind,
      kind: 'oauth-kind',
      description: {
        ...s3Kind.description,
        displayName: 'Cloud Drive',
        fields: [
          { name: 'clientId', kind: 'text', label: 'Client ID', hint: null, required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
          { name: 'authorizedAccount', kind: 'authorization', label: 'Account', hint: 'Publish the app first.', required: false, default: null, choices: [], monospace: false, advanced: false, visibleWhen: null, secret: false }
        ]
      }
    } as typeof s3Kind;
    const target = new TargetDraftState(() => [accountKind], (key) => key);
    target.start(accountKind);

    const fields = render(ConnectionBox, { props: { target, part: 'fields', location: { hostname: '192.168.1.67', port: '9000', protocol: 'https:' } } });
    expect(screen.getByText('Laganor builds this address from the address the console is open with. Connect the account from the same address later too.')).toBeTruthy();
    expect(screen.getByText(/refuse a redirect address with an IP address/).textContent).toContain('localhost:9000');
    expect(screen.getByText('ssh -L 9000:192.168.1.67:9000 192.168.1.67')).toBeTruthy();
    fields.unmount();

    const named = render(ConnectionBox, { props: { target, part: 'account', location: { hostname: 'yekdev.local', port: '8443', protocol: 'https:' } } });
    expect(screen.getByText('Publish the app first.')).toBeTruthy();
    expect(screen.getByText(/refuse a redirect address with a local name like yekdev\.local/)).toBeTruthy();
    expect(screen.getByText('ssh -L 8443:localhost:8443 yekdev.local')).toBeTruthy();
    named.unmount();

    render(ConnectionBox, { props: { target, part: 'account', location: { hostname: 'backup.example.com', port: '8443', protocol: 'https:' } } });
    expect(screen.getByText('Publish the app first.')).toBeTruthy();
    expect(screen.queryByText(/refuse a redirect address/)).toBeNull();
  });

  it('lists the preparation steps in Google Cloud for the kind of Google Drive account', async () => {
    const driveKind = {
      ...s3Kind,
      kind: 'google-drive',
      description: {
        ...s3Kind.description,
        displayName: 'Google Drive',
        fields: []
      }
    } as unknown as typeof s3Kind;
    const target = new TargetDraftState(() => [driveKind], (key) => key);
    target.start(driveKind);

    render(ConnectionBox, { props: { target, part: 'fields', location: { hostname: 'backup.example.com', port: '8443', protocol: 'https:' } } });
    const guide = screen.getByRole('note');
    expect(guide.textContent).toContain('Google Auth Platform, Clients: create a client of type Web application');
    expect(screen.getByRole('link', { name: 'console.cloud.google.com' }).getAttribute('href')).toBe(['https:', '', 'console.cloud.google.com'].join('/'));
    expect(screen.getByRole('link', { name: 'Step-by-step guide' }).getAttribute('href')).toBe(['https:', '', 'laganor.com/docs/storage-google-drive/'].join('/'));
    target.form = { ...target.form, values: { ...target.form.values, account: 'shared-drive' } };
    await tick();
    expect(screen.getByRole('note').textContent).toContain('IAM & Admin, Service accounts');
  });

  it('keeps the connection step done when a later step changes and opens it again when a connection field changes', async () => {
    const target = new TargetDraftState(() => [folderKind], (key) => key);
    target.start(folderKind);
    target.form = { ...target.form, name: 'NAS', values: { ...target.form.values, root: 'D:/backups' } };
    const saved = { ...draft([], false, false), kind: folderKind.kind, settings: { root: 'D:/backups' } };
    vi.stubGlobal('fetch', async (_input: RequestInfo | URL, init?: RequestInit) =>
      new Response(JSON.stringify(saved), { status: init?.method === 'POST' ? 201 : 200, headers: { 'Content-Type': 'application/json' } }));

    expect(await target.sync()).toBe(true);
    expect(target.synced).toBe(true);
    target.form = { ...target.form, limitOn: true, lockOn: true, keepDaily: '3' };
    expect(target.synced).toBe(true);
    target.form = { ...target.form, values: { ...target.form.values, root: 'E:/elsewhere' } };
    expect(target.synced).toBe(false);
  });
});
