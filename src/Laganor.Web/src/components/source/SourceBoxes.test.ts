import { fireEvent, render, screen } from '@testing-library/svelte';
import { beforeEach, describe, expect, it } from 'vitest';
import type { Engine, PreflightCheck, SourceDraft } from '../../lib/api/types';
import { i18n } from '../../lib/i18n.svelte';
import { SourceDraftState } from '../../lib/sourceDraft.svelte';
import ChecksBox from './ChecksBox.svelte';
import ConnectionBox from './ConnectionBox.svelte';
import DatabasesBox from './DatabasesBox.svelte';
import EngineBox from './EngineBox.svelte';

const engine = (id: string, displayName: string, overrides: Partial<Engine> = {}): Engine => ({
  id,
  backupMethods: [],
  requiresSharedStaging: false,
  supportsNativeVerify: false,
  supportsProvisioning: false,
  supportsGlobalsRestore: false,
  settings: [],
  displayName,
  defaultPort: null,
  signInModes: ['password'],
  supportsEncryptionChoice: true,
  certificateAuthoritySetting: null,
  certificateAuthorityRequiredForVerification: false,
  databaseDetailLabel: null,
  passwordSignInLabel: null,
  ...overrides
});

const engines = [
  engine('sqlserver', 'SQL Server', { defaultPort: 1433, requiresSharedStaging: true, signInModes: ['service-account', 'password'], passwordSignInLabel: 'SQL login', permissionsHint: 'The login needs BACKUP DATABASE.' }),
  engine('postgresql', 'PostgreSQL', { defaultPort: 5432 })
];

const check = (kind: string, status: string, name: string): PreflightCheck => ({
  kind,
  finding: `${kind}-finding`,
  severity: status === 'error' ? 'error' : status === 'warning' ? 'warning' : 'information',
  status,
  message: '',
  fix: status === 'ok' ? null : 'Do something.',
  arguments: null,
  name,
  detail: `${name} detail`,
  technicalDetail: null
});

function draftWith(checks: PreflightCheck[], acknowledged: { kind: string; finding: string }[] = [], canEnable = false): SourceDraft {
  return {
    id: 'd1',
    engine: 'sqlserver',
    name: 'ERP',
    requestedId: null,
    effectiveId: 'erp',
    idProblem: null,
    connection: { host: 'h', port: 1433, userName: null, connectTimeoutSeconds: 15 },
    signIn: 'service-account',
    encrypt: true,
    acceptUnverifiedCertificate: false,
    certificateAuthorityPath: null,
    databases: { mode: 'all-user-databases', include: [], exclude: [], includeSystemDatabases: false },
    stagingDirectory: 'D:\\staging\\erp',
    serverStagingDirectory: null,
    defaultStagingDirectory: 'D:\\staging\\erp',
    passwordSet: false,
    revision: 1,
    expiresUtc: '2026-12-02T16:00:00Z',
    checks: {
      runUtc: '2026-12-02T14:31:52Z',
      current: true,
      failed: checks.filter((item) => item.status === 'error').length,
      warnings: checks.filter((item) => item.status === 'warning').length,
      result: { ready: true, errors: 0, warnings: 0, checks }
    },
    acknowledgements: acknowledged,
    canEnable,
    enableBlockedBy: canEnable ? null : 'source-draft.checks-unacknowledged'
  };
}

function state(): SourceDraftState {
  const source = new SourceDraftState(() => engines, i18n.t);
  source.start(engines[0] ?? null);
  return source;
}

describe('add-source boxes', () => {
  beforeEach(() => i18n.setLanguage('en'));

  it('list the engines from the API and derive the identifier until it is edited', async () => {
    const source = state();
    render(EngineBox, { source, engines, existing: ['erp-production'] });

    expect(screen.getAllByRole('radio').map((radio) => radio.closest('label')?.textContent?.trim())).toEqual(['SQL Server', 'PostgreSQL']);
    await fireEvent.input(screen.getByLabelText('Name'), { target: { value: 'ERP production' } });
    expect(screen.getByLabelText('Identifier')).toHaveProperty('value', 'erp-production-2');
    await fireEvent.input(screen.getByLabelText('Identifier'), { target: { value: 'ERP' } });
    expect(screen.getByText('Use lower-case letters, digits and inner hyphens only.')).toBeTruthy();
    expect(source.form.identifierEdited).toBe(true);
  });

  it('show Runs as for the service account and the engine label for the password mode', async () => {
    const source = state();
    render(ConnectionBox, { source, machine: { hostName: 'BACKUP-01', domain: 'CORP', kind: 'domain-member', operatingSystem: 'windows', account: 'CORP\\svc-laganor', networkAccount: null, elevated: false } });

    expect(screen.getByRole('radio', { name: 'Windows account of the service' })).toHaveProperty('checked', true);
    expect(screen.getByText('CORP\\svc-laganor')).toBeTruthy();
    expect(screen.getByRole('textbox', { name: 'Port' })).toHaveProperty('value', '1433');
    expect(screen.getByRole('radiogroup', { name: 'Sign-in' }).getAttribute('aria-describedby')).toBe('s-permissions');
    expect(screen.getByText('The login needs BACKUP DATABASE.')).toBeTruthy();
    await fireEvent.click(screen.getByRole('radio', { name: 'SQL login' }));
    expect(screen.getByLabelText('User name')).toBeTruthy();
    expect(screen.getByText('The login needs BACKUP DATABASE.')).toBeTruthy();
    expect(screen.getByRole('switch', { name: 'Encrypt the connection' })).toHaveProperty('checked', true);
  });

  it('count found and selected databases and show the detail column only when the engine has one', async () => {
    const source = state();
    source.databases = {
      detailLabel: 'Recovery model',
      databases: [
        { name: 'Billing', state: 'ONLINE', sizeBytes: 412 * 1024 ** 3, online: true, system: false, detail: 'full', detailText: 'Full' },
        { name: 'ReportingTemp', state: 'OFFLINE', sizeBytes: 0, online: false, system: false, detail: 'simple', detailText: 'Simple' },
        { name: 'master', state: 'ONLINE', sizeBytes: 1024, online: true, system: true, detail: 'simple', detailText: 'Simple' }
      ],
      diagnostic: null,
      errorDetail: null
    };
    render(DatabasesBox, { source });

    expect(screen.getByText('3 found, 2 selected')).toBeTruthy();
    expect(screen.getByRole('columnheader', { name: 'Recovery model' })).toBeTruthy();
    expect(screen.getByText('Offline').className).toContain('tx-warn');
    expect(screen.getByText('unknown')).toBeTruthy();
    await fireEvent.click(screen.getByRole('switch', { name: 'Back up ReportingTemp' }));
    expect(screen.getByText('3 found, 1 selected')).toBeTruthy();
    expect(screen.getByText('Include system databases (master)')).toBeTruthy();
  });

  it('say first whether the source is ready, list problems first, offer acknowledgement and keep enabling disabled until allowed', async () => {
    const source = state();
    source.draft = draftWith([check('core.connection', 'ok', 'Connection'), check('core.schedule', 'warning', 'Schedule overlap'), check('core.scope', 'error', 'Databases to back up')]);
    render(ChecksBox, { source, canAdminister: true, onsave: () => Promise.resolve() });

    const verdict = screen.getByRole('status');
    expect(verdict.textContent).toBe('Not ready: 1 problem must be fixed before this source can run: Databases to back up');
    expect(verdict.className).toContain('tx-bad');
    expect(screen.getAllByRole('row').slice(1).map((row) => row.querySelector('th')?.textContent)).toEqual(['Databases to back up', 'Schedule overlap']);
    expect(screen.queryByText('Passed')).toBeNull();
    await fireEvent.click(screen.getByRole('button', { name: 'Show 1 passed check' }));
    expect(screen.getByText('Passed').className).not.toMatch(/tx-(warn|bad)/);
    expect(screen.getByText('Warning').className).toContain('tx-warn');
    expect(screen.getByText('Failed').className).toContain('tx-bad');
    expect(screen.getByRole('button', { name: 'Acknowledge Schedule overlap' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Save and enable' })).toHaveProperty('disabled', true);
    expect(screen.getByText('run 14:31:52, 1 failed, 1 warning')).toBeTruthy();
  });

  it('enable saving when every warning is acknowledged', () => {
    const source = state();
    source.draft = draftWith([check('core.schedule', 'warning', 'Schedule overlap')], [{ kind: 'core.schedule', finding: 'core.schedule-finding' }], true);
    render(ChecksBox, { source, canAdminister: true, onsave: () => Promise.resolve() });

    expect(screen.getByText('Warning, acknowledged')).toBeTruthy();
    expect(screen.getByRole('status').textContent).toBe('Ready: every check passed or was acknowledged.');
    expect(screen.queryByRole('button', { name: /Acknowledge/ })).toBeNull();
    expect(screen.getByRole('button', { name: 'Save and enable' })).toHaveProperty('disabled', false);
  });
});
