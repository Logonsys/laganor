import { fireEvent, render, screen } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Engine, Machine, PreflightCheck, SourceDraft, StagingFacts, StagingFix } from '../../lib/api/types';
import { i18n } from '../../lib/i18n.svelte';
import { SourceDraftState } from '../../lib/sourceDraft.svelte';
import FixPanel from './FixPanel.svelte';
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

const windowsAgent: Machine = { hostName: 'BACKUP-01', domain: 'CORP', kind: 'domain-member', operatingSystem: 'windows', account: 'NT SERVICE\\laganord', networkAccount: 'CORP\\BACKUP-01$', elevated: true };

function facts(overrides: Partial<StagingFacts> = {}): StagingFacts {
  return {
    required: true,
    scenario: 'domain-member',
    location: 'other-machine',
    serverMachine: 'SQL01',
    serverDomain: 'CORP',
    serverPlatform: 'windows',
    writesAs: 'NT Service\\MSSQLSERVER',
    seenAs: 'CORP\\SQL01$',
    seenAsKind: 'machine-account',
    agent: windowsAgent,
    defaultStagingDirectory: 'D:\\staging\\erp',
    suggestedAgentDirectory: 'D:\\staging\\erp',
    suggestedServerDirectory: '\\\\backup-01\\laganor-staging\\erp',
    diagnostic: null,
    ...overrides
  };
}

function fix(overrides: Partial<StagingFix> = {}): StagingFix {
  return {
    scenario: 'domain-member',
    finding: 'staging.fix.share-and-grant',
    summary: { template: 'Laganor will share the folder.', values: {} },
    canApply: true,
    applyBlocked: null,
    shell: 'powershell',
    commands: ['New-Item'],
    undo: [],
    serverShell: null,
    serverName: 'sql01',
    serverCommands: [],
    serverUndo: [],
    checklist: [],
    paths: { agentDirectory: 'D:\\staging\\erp', serverDirectory: '\\\\backup-01\\laganor-staging\\erp' },
    layout: 'agent-share',
    layouts: ['agent-share', 'server-share'],
    ...overrides
  };
}

const serverShare = fix({
  finding: 'staging.fix.server-share',
  summary: { template: 'SQL01 keeps the folder.', values: {} },
  canApply: false,
  applyBlocked: { template: 'Run the script on the other machine.', values: {} },
  commands: [],
  serverShell: 'powershell',
  serverCommands: ['New-SmbShare'],
  paths: { agentDirectory: '\\\\sql01\\laganor-staging\\erp', serverDirectory: 'C:\\LaganorStaging\\erp' },
  layout: 'server-share'
});

const staging: PreflightCheck = {
  kind: 'core.server-write-access',
  finding: 'core.server-write-access-denied',
  severity: 'error',
  status: 'error',
  message: '',
  fix: 'Give access.',
  arguments: null,
  name: 'Database server writes to the staging folder',
  detail: 'Access is denied.',
  technicalDetail: null
};

describe('starting the form', () => {
  it('keeps what was typed before the engines were loaded', () => {
    const state = new SourceDraftState(() => [sqlServer], i18n.t);
    state.form = { ...state.form, name: 'ERP', host: 'sql-01', port: '1434', portEdited: true };

    state.start(sqlServer);

    expect(state.form).toMatchObject({ engine: 'sqlserver', name: 'ERP', host: 'sql-01', port: '1434', signIn: 'service-account' });
  });

  it('uses the default port when none was typed', () => {
    const state = new SourceDraftState(() => [sqlServer], i18n.t);
    state.form = { ...state.form, name: 'ERP' };

    state.start(sqlServer);

    expect(state.form).toMatchObject({ name: 'ERP', port: '1433' });
  });
});

function source(): SourceDraftState {
  const state = new SourceDraftState(() => [sqlServer], i18n.t);
  state.start(sqlServer);
  state.draft = { id: 'd1', engine: 'sqlserver', stagingDirectory: 'D:\\staging\\erp', defaultStagingDirectory: 'D:\\staging\\erp' } as SourceDraft;
  return state;
}

function respond(handler: (url: string) => unknown): string[] {
  const urls: string[] = [];
  vi.stubGlobal('fetch', async (input: RequestInfo | URL) => {
    const url = String(input);
    urls.push(url);
    return new Response(JSON.stringify(handler(url)), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  return urls;
}

describe('staging folder and its fix', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('fill both paths from what was detected until a path is edited', async () => {
    const state = source();
    let next = facts({ suggestedAgentDirectory: '\\\\sql01\\laganor-staging\\erp', suggestedServerDirectory: 'C:\\LaganorStaging\\erp' });
    respond(() => next);

    await state.loadStaging();
    expect([state.form.stagingAgent, state.form.stagingServer]).toEqual(['\\\\sql01\\laganor-staging\\erp', 'C:\\LaganorStaging\\erp']);

    next = facts();
    await state.loadStaging();
    expect([state.form.stagingAgent, state.form.stagingServer]).toEqual(['', '\\\\backup-01\\laganor-staging\\erp']);

    render(StagingBox, { source: state, defaultAgent: 'D:\\staging\\erp', machine: windowsAgent });
    await fireEvent.input(screen.getByLabelText('As SQL Server sees it'), { target: { value: '\\\\backup-01\\other\\erp' } });
    next = facts({ suggestedServerDirectory: '\\\\backup-01\\laganor-staging\\new' });
    await state.loadStaging();
    expect(state.form.stagingServer).toBe('\\\\backup-01\\other\\erp');
  });

  it('keep the server path equal to the folder when SQL Server runs on this machine', async () => {
    const state = source();
    respond(() => facts({ scenario: 'same-machine', location: 'this-machine', suggestedServerDirectory: 'D:\\staging\\erp' }));
    await state.loadStaging();
    render(StagingBox, { source: state, defaultAgent: 'D:\\staging\\erp', machine: windowsAgent });

    expect(screen.getByLabelText('As SQL Server sees it')).toHaveProperty('value', 'D:\\staging\\erp');
    await fireEvent.input(screen.getByLabelText('As Laganor sees it'), { target: { value: 'E:\\stage\\erp' } });

    expect(state.form.stagingServer).toBe('E:\\stage\\erp');
    expect(screen.getByLabelText('As SQL Server sees it')).toHaveProperty('value', 'E:\\stage\\erp');
  });

  it('warn about an empty server path on another machine, name SMB on port 445 and an account this machine cannot find', () => {
    const state = source();
    state.staging = facts({ seenAsKnownHere: false });
    render(StagingBox, { source: state, defaultAgent: 'D:\\staging\\erp', machine: windowsAgent });

    expect(screen.getByLabelText('As SQL Server sees it').getAttribute('placeholder')).toBeNull();
    expect(screen.getByText('SQL Server runs on another machine, so it needs its own path to this folder.')).toBeTruthy();
    expect(screen.getByText(/SMB \(TCP 445\)/)).toBeTruthy();
    expect(screen.getByText(/This machine cannot find/).textContent).toContain('CORP\\SQL01$');
  });

  it('offer the folder on the database server as the alternative and take its paths on request', async () => {
    const state = source();
    state.staging = facts();
    state.fix = fix();
    const urls = respond(() => serverShare);
    render(FixPanel, { source: state, check: staging, canAdminister: true });

    expect(screen.getByRole('radio', { name: 'On this machine (recommended)' })).toHaveProperty('checked', true);
    await fireEvent.click(screen.getByRole('radio', { name: 'On sql01' }));
    await vi.waitFor(() => expect(state.fix?.layout).toBe('server-share'));

    expect(urls.at(-1)).toContain('/source-drafts/d1/staging-fix?layout=server-share');
    expect(screen.getByRole('button', { name: 'Apply for me' })).toHaveProperty('disabled', true);
    await fireEvent.click(screen.getByRole('button', { name: 'Use these paths' }));
    expect([state.form.stagingAgent, state.form.stagingServer]).toEqual(['\\\\sql01\\laganor-staging\\erp', 'C:\\LaganorStaging\\erp']);
    expect(screen.getByRole('button', { name: 'Use these paths' })).toHaveProperty('disabled', true);
    expect(screen.getByRole('status').textContent).toContain('The staging folder uses these paths now.');
  });
});
