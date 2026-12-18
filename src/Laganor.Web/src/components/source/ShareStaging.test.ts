import { fireEvent, render, screen, waitFor } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Engine, Machine, SourceDraft, StagingFacts, StagingShare } from '../../lib/api/types';
import { i18n } from '../../lib/i18n.svelte';
import { SourceDraftState } from '../../lib/sourceDraft.svelte';
import { toRequest } from '../../lib/sourceForm';
import StagingBox from './StagingBox.svelte';

const sqlServer: Engine = {
  id: 'sqlserver',
  backupMethods: [],
  requiresSharedStaging: true,
  supportsNativeVerify: true,
  supportsProvisioning: false,
  supportsGlobalsRestore: false,
  settings: [],
  displayName: 'SQL Server',
  defaultPort: 1433,
  signInModes: ['service-account', 'password'],
  supportsEncryptionChoice: true,
  certificateAuthoritySetting: null,
  certificateAuthorityRequiredForVerification: false,
  databaseDetailLabel: null,
  passwordSignInLabel: 'SQL login'
};

const container: Machine = { hostName: 'laganor', domain: null, kind: 'container', operatingSystem: 'linux', account: 'laganor', networkAccount: null, elevated: false };

const suggested: StagingShare = {
  host: 'sql01',
  port: null,
  share: 'laganor-staging',
  serverRoot: 'C:\\LaganorStaging',
  domain: 'SQL01',
  userName: 'laganor-staging',
  requireEncryption: true,
  passwordStored: false,
  address: '\\\\sql01\\laganor-staging'
};

function facts(share: StagingShare = suggested): StagingFacts {
  return {
    required: true,
    scenario: 'linux-agent-windows-server',
    location: 'other-machine',
    serverMachine: 'SQL01',
    serverDomain: 'CORP',
    serverPlatform: 'windows',
    writesAs: 'NT Service\\MSSQLSERVER',
    seenAs: null,
    seenAsKind: 'local',
    agent: container,
    defaultStagingDirectory: '/var/lib/laganor/staging/erp',
    suggestedAgentDirectory: '/var/lib/laganor/staging/erp',
    suggestedServerDirectory: null,
    diagnostic: null,
    suggestedShare: share,
    shareRecommended: true
  };
}

function draft(share: StagingShare | null = null): SourceDraft {
  return {
    id: 'd1',
    engine: 'sqlserver',
    effectiveId: 'erp',
    name: 'ERP',
    connection: { host: 'sql01', port: null, userName: null, connectTimeoutSeconds: 15 },
    signIn: 'service-account',
    encrypt: true,
    acceptUnverifiedCertificate: false,
    certificateAuthorityPath: null,
    databases: { mode: 'all-user-databases', include: [], exclude: [], includeSystemDatabases: false },
    stagingDirectory: '/var/lib/laganor/staging/erp',
    serverStagingDirectory: 'C:\\LaganorStaging\\erp',
    defaultStagingDirectory: '/var/lib/laganor/staging/erp',
    stagingShare: share
  } as unknown as SourceDraft;
}

function source(): SourceDraftState {
  const state = new SourceDraftState(() => [sqlServer], i18n.t);
  state.start(sqlServer);
  state.draft = draft();
  return state;
}

function respond(handler: (url: string, method: string) => unknown): string[] {
  const calls: string[] = [];
  vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    calls.push(`${method} ${url}`);
    return new Response(JSON.stringify(handler(url, method)), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  return calls;
}

describe('the staging share', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('is chosen and filled in for a container that reaches SQL Server on another Windows machine', async () => {
    const state = source();
    respond(() => facts());

    await state.loadStaging();

    expect(state.form.stagingAccess).toBe('share');
    expect(state.form.stagingServer).toBe('C:\\LaganorStaging\\erp');
    expect(state.form.share).toMatchObject({ host: 'sql01', name: 'laganor-staging', account: 'local-user', user: 'laganor-staging' });
    const request = toRequest(state.form, sqlServer, []);
    expect(request.stagingDirectory).toBeNull();
    expect(request.serverStagingDirectory).toBe('C:\\LaganorStaging\\erp');
    expect(request.stagingShare).toMatchObject({ host: 'sql01', share: 'laganor-staging', serverRoot: 'C:\\LaganorStaging', userName: 'laganor-staging', domain: 'SQL01' });
  });

  it('downloads the script, lists what it does and waits until Laganor reaches the share', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:script', revokeObjectURL: () => undefined }));
    const state = source();
    state.staging = facts();
    state.useShare(true);
    let reached = false;
    const calls = respond((url) => {
      if (url.endsWith('/staging-share/script')) {
        return { fileName: 'laganor-staging-sql01.ps1', script: 'Write-Host', steps: ['Creates the local user laganor-staging.', 'Tests the share.'], share: { ...suggested, passwordStored: true } };
      }
      if (url.endsWith('/staging-share/test')) {
        return reached
          ? { success: true, code: null, text: null, fix: null, dialect: '3.1.1', isEncrypted: true, isSigned: false, cipher: 'AES-128-GCM', freeBytes: 1 }
          : { success: false, code: 'core.share-unreachable', text: 'SQL01 does not answer.', fix: 'Run the script.', dialect: null, isEncrypted: false, isSigned: false, cipher: null, freeBytes: null };
      }
      return draft({ ...suggested, passwordStored: true });
    });
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    expect(screen.getByRole('radio', { name: 'Share on SQL01' })).toBeTruthy();
    await fireEvent.click(screen.getByRole('button', { name: 'Download script for SQL01' }));

    await screen.findByText('Run it on SQL01 as administrator.');
    expect(screen.getByText('Creates the local user laganor-staging.')).toBeTruthy();
    expect(screen.getByText("The script holds the new user's password and clears it after it runs.")).toBeTruthy();
    expect(await screen.findByText('Waiting for the script on SQL01.')).toBeTruthy();
    expect(calls).toContain('POST /api/v1/source-drafts/d1/staging-share/script');

    reached = true;
    await vi.advanceTimersByTimeAsync(5000);
    await waitFor(() => expect(screen.getByText('Laganor reached the share: SMB 3.1.1, encrypted.')).toBeTruthy());
    vi.useRealTimers();
  });

  it('offers a test when Laganor already has the password for that machine and shows a failed test with its fix', async () => {
    const state = source();
    state.staging = facts({ ...suggested, passwordStored: true });
    state.useShare(true);
    respond((url) =>
      url.endsWith('/staging-share/test')
        ? { success: false, code: 'core.share-sign-in-failed', text: 'SQL01 rejected SQL01\\laganor-staging.', fix: 'Run the script again or enter the password again.', dialect: null, isEncrypted: false, isSigned: false, cipher: null, freeBytes: null }
        : draft({ ...suggested, passwordStored: true })
    );
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    expect(screen.getByText('Laganor already has a share on SQL01.')).toBeTruthy();
    expect(screen.queryByLabelText('Shared folder on SQL01')).toBeNull();
    await fireEvent.click(screen.getByRole('button', { name: 'Test the share' }));

    await screen.findByText('SQL01 rejected SQL01\\laganor-staging.');
    expect(screen.getByText('Run the script again or enter the password again.')).toBeTruthy();
  });

  it('offers the script again for a share Laganor already has, with its folder and account', async () => {
    const state = source();
    state.staging = facts({ ...suggested, passwordStored: true });
    state.useShare(true);
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    expect(screen.queryByRole('button', { name: 'Download script for SQL01' })).toBeNull();
    await fireEvent.click(screen.getByRole('button', { name: 'Set the share up again with a script' }));

    expect(screen.getByRole('button', { name: 'Download script for SQL01' })).toBeTruthy();
    expect(screen.getByLabelText('Shared folder on SQL01')).toBeTruthy();
    expect(screen.getByRole('radio', { name: 'New local user' })).toBeTruthy();
    expect(screen.queryByText('Laganor already has a share on SQL01.')).toBeNull();
  });

  it('does not take a password typed for an existing share as a share the script made', async () => {
    const state = source();
    state.staging = facts();
    state.useShare(true);
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    await fireEvent.click(screen.getByRole('button', { name: 'Use an existing share' }));
    state.form = { ...state.form, share: { ...state.form.share, user: 'CORP\\admin', passwordStored: true } };
    await fireEvent.click(await screen.findByRole('button', { name: 'Create the share with a script' }));

    expect(screen.getByRole('button', { name: 'Download script for SQL01' })).toBeTruthy();
    expect(screen.queryByText('Laganor already has a share on SQL01.')).toBeNull();
    expect(state.form.share).toMatchObject({ user: 'laganor-staging', passwordStored: false });
  });

  it('lets the script share a folder on another drive and moves the folder of the source into it', async () => {
    const state = source();
    state.staging = facts();
    state.useShare(true);
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    const root = screen.getByLabelText('Shared folder on SQL01');
    await fireEvent.focus(root);
    await fireEvent.input(root, { target: { value: 'E:\\Laganor' } });
    await fireEvent.blur(root);

    expect(screen.getByRole('button', { name: 'Download script for SQL01' })).toBeTruthy();
    expect((screen.getByLabelText('Folder on SQL01') as HTMLInputElement).value).toBe('E:\\Laganor\\erp');
    const request = toRequest(state.form, sqlServer, []);
    expect(request.serverStagingDirectory).toBe('E:\\Laganor\\erp');
    expect(request.stagingShare).toMatchObject({ serverRoot: 'E:\\Laganor' });
  });

  it('takes an existing share and splits the domain from the user', async () => {
    const state = source();
    state.staging = facts();
    state.useShare(true);
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    await fireEvent.click(screen.getByRole('button', { name: 'Use an existing share' }));
    await fireEvent.input(screen.getByLabelText('User'), { target: { value: 'CORP\\backup-svc' } });
    await fireEvent.input(screen.getByLabelText('Password'), { target: { value: 'secret' } });

    expect(screen.getByLabelText('Shared folder on SQL01')).toBeTruthy();
    expect(toRequest(state.form, sqlServer, []).stagingShare).toMatchObject({ domain: 'CORP', userName: 'backup-svc', password: 'secret' });
  });

  it('takes a user written as user@domain whole, with no domain beside it', async () => {
    const state = source();
    state.staging = facts();
    state.useShare(true);
    render(StagingBox, { source: state, defaultAgent: '/var/lib/laganor/staging/erp', machine: container });

    await fireEvent.click(screen.getByRole('button', { name: 'Use an existing share' }));
    await fireEvent.input(screen.getByLabelText('User'), { target: { value: 'backup-svc@corp.example.com' } });

    expect(screen.getByText('As DOMAIN\\user or user@domain.')).toBeTruthy();
    expect(toRequest(state.form, sqlServer, []).stagingShare).toMatchObject({ domain: '', userName: 'backup-svc@corp.example.com' });
  });

  it('keeps the folder on this machine when the user switches back', () => {
    const state = source();
    state.staging = facts();
    state.useShare(true);
    state.useShare(false);

    expect(state.form.stagingAccess).toBe('folder');
    expect(toRequest(state.form, sqlServer, []).stagingShare).toBeUndefined();
  });
});
