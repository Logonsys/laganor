import { describe, expect, it } from 'vitest';
import type { DraftDatabase, Engine, PreflightCheck, SourceDraft } from './api/types';
import { matchRoute, hrefFor } from './router.svelte';
import { connectionKey } from './sourceDraft.svelte';
import {
  formFromDraft,
  changeScope,
  checkTone,
  deriveIdentifier,
  emptyForm,
  fixableCheck,
  identifierProblem,
  isAcknowledged,
  isDirty,
  isSelected,
  moveShareFolder,
  needsAcknowledgement,
  selectionCounts,
  setAllDatabases,
  snapshot,
  stateKey,
  toggleDatabase,
  toRequest,
  withEngine
} from './sourceForm';
import { joinPath, stagingDefault } from './stagingPath';

const engine = (id: string, overrides: Partial<Engine> = {}): Engine => ({
  id,
  backupMethods: [],
  requiresSharedStaging: false,
  supportsNativeVerify: false,
  supportsProvisioning: false,
  supportsGlobalsRestore: false,
  settings: [],
  displayName: id,
  defaultPort: null,
  signInModes: ['password'],
  supportsEncryptionChoice: true,
  certificateAuthoritySetting: null,
  certificateAuthorityRequiredForVerification: false,
  databaseDetailLabel: null,
  passwordSignInLabel: null,
  ...overrides
});

const sqlServer = engine('sqlserver', { displayName: 'SQL Server', defaultPort: 1433, requiresSharedStaging: true, signInModes: ['service-account', 'password'] });
const postgres = engine('postgresql', { displayName: 'PostgreSQL', defaultPort: 5432 });

const database = (name: string, system = false, online = true): DraftDatabase => ({
  name,
  state: online ? 'ONLINE' : 'OFFLINE',
  sizeBytes: 1024,
  online,
  system,
  detail: null,
  detailText: null
});

const databases = [database('Billing'), database('Ledger'), database('ReportingTemp', false, false), database('master', true), database('msdb', true)];

const check = (kind: string, status: string, finding = kind + '-finding'): PreflightCheck => ({
  kind,
  finding,
  severity: status === 'error' ? 'error' : status === 'warning' ? 'warning' : 'information',
  status,
  message: '',
  fix: null,
  arguments: null,
  name: kind,
  detail: '',
  technicalDetail: null
});

describe('identifiers', () => {
  it('derive like the server: accents removed, separators collapsed, at most 32 characters', () => {
    expect(deriveIdentifier('ERP production', [])).toBe('erp-production');
    expect(deriveIdentifier('  \u00c7a\u011fr\u0131  Merkezi / \u0130zmir ', [])).toBe('cagr-merkezi-izmir');
    expect(deriveIdentifier('\u00dcnl\u00fc M\u00fc\u015fteri \u015eubesi', [])).toBe('unlu-musteri-subesi');
    expect(deriveIdentifier('a'.repeat(40), [])).toHaveLength(32);
    expect(deriveIdentifier('***', [])).toBe('server');
    expect(deriveIdentifier('ERP production', ['erp-production', 'ERP-PRODUCTION-2'])).toBe('erp-production-3');
  });

  it('report the same problems as the server rules', () => {
    expect(identifierProblem('erp', [])).toBeNull();
    expect(identifierProblem('', [])).toBe('required');
    expect(identifierProblem('ERP', [])).toBe('invalid');
    expect(identifierProblem('-erp', [])).toBe('invalid');
    expect(identifierProblem('a'.repeat(33), [])).toBe('too-long');
    expect(identifierProblem('erp', ['ERP'])).toBe('taken');
  });
});

describe('engine choice', () => {
  it('fills the default port and keeps a supported sign-in mode', () => {
    const form = withEngine(emptyForm(sqlServer), postgres);
    expect(emptyForm(sqlServer).port).toBe('1433');
    expect(emptyForm(sqlServer).signIn).toBe('service-account');
    expect(form.port).toBe('5432');
    expect(form.signIn).toBe('password');
  });

  it('keeps a port the user typed', () => {
    const form = withEngine({ ...emptyForm(sqlServer), port: '14330', portEdited: true }, postgres);
    expect(form.port).toBe('14330');
  });
});

describe('database selection', () => {
  it('counts every database found and the selected ones for both scopes', () => {
    const all = { ...emptyForm(sqlServer), excluded: ['ReportingTemp'] };
    expect(selectionCounts(all, databases)).toEqual({ found: 5, selected: 2 });
    expect(selectionCounts({ ...all, includeSystem: true }, databases)).toEqual({ found: 5, selected: 4 });
    const picked = changeScope(all, 'explicit-list', databases);
    expect(picked.picked).toEqual(['Billing', 'Ledger']);
    expect(selectionCounts(toggleDatabase(picked, 'Ledger', false), databases).selected).toBe(1);
    expect(changeScope(toggleDatabase(picked, 'Ledger', false), 'all-user-databases', databases).excluded).toEqual(['Ledger', 'ReportingTemp']);
  });

  it('switches every user database on or off at once', () => {
    const picked = { ...emptyForm(sqlServer), scope: 'explicit-list' as const, picked: ['Billing'] };
    expect(setAllDatabases(picked, true, databases).picked).toEqual(['Billing', 'Ledger', 'ReportingTemp']);
    expect(setAllDatabases(picked, false, databases).picked).toEqual([]);
    const all = { ...emptyForm(sqlServer), excluded: ['Ledger'] };
    expect(setAllDatabases(all, true, databases)).toMatchObject({ scope: 'all-user-databases', excluded: [] });
    expect(selectionCounts(setAllDatabases(all, false, databases), databases).selected).toBe(0);
  });

  it('switches a database off by excluding it from all user databases', () => {
    const form = toggleDatabase(emptyForm(sqlServer), 'Billing', false);
    expect(form.excluded).toEqual(['Billing']);
    expect(isSelected(form, database('Billing'))).toBe(false);
    expect(isSelected(toggleDatabase(form, 'Billing', true), database('Billing'))).toBe(true);
  });

  it('builds the request without a user name for the service account and with system databases for a picked list', () => {
    const service = toRequest({ ...emptyForm(sqlServer), host: ' sql01 ', userName: 'sa' }, sqlServer, databases);
    expect(service.connection).toEqual({ host: 'sql01', port: 1433, userName: null });
    expect(service.password).toBeUndefined();
    const picked = toRequest({ ...emptyForm(sqlServer), signIn: 'password', userName: 'backup', password: 'x', scope: 'explicit-list', picked: ['Billing'], includeSystem: true }, sqlServer, databases);
    expect(picked.connection?.userName).toBe('backup');
    expect(picked.password).toBe('x');
    expect(picked.databases).toEqual({ mode: 'explicit-list', include: ['Billing', 'master', 'msdb'], exclude: [], includeSystemDatabases: true });
    expect(toRequest({ ...emptyForm(postgres), stagingServer: '/ignored' }, postgres, []).serverStagingDirectory).toBeNull();
  });

  it('keeps the password out of the sync snapshot', () => {
    const request = toRequest({ ...emptyForm(postgres), password: 'secret-value' }, postgres, []);
    expect(snapshot(request)).not.toContain('secret-value');
  });

  it('notices typed data but not the defaults of the chosen engine', () => {
    const initial = emptyForm(sqlServer);
    expect(isDirty(withEngine(initial, postgres), initial)).toBe(false);
    expect(isDirty({ ...initial, name: 'ERP' }, initial)).toBe(true);
  });

  it('changes the connection key only when connection fields change', () => {
    const form = emptyForm(sqlServer);
    expect(connectionKey({ ...form, name: 'other' })).toBe(connectionKey(form));
    expect(connectionKey({ ...form, host: 'sql02' })).not.toBe(connectionKey(form));
  });

  it('normalizes database states into catalog keys', () => {
    expect(stateKey('READ_ONLY')).toBe('read-only');
    expect(stateKey('RECOVERY_PENDING')).toBe('recovery-pending');
    expect(stateKey(null)).toBe('');
  });
});

describe('checks', () => {
  it('colour only exceptions', () => {
    expect(checkTone(check('core.connection', 'ok'))).toBe('calm');
    expect(checkTone(check('core.schedule', 'warning'))).toBe('warn');
    expect(checkTone(check('core.staging', 'error'))).toBe('bad');
    expect(checkTone(check('core.server-file-readable', 'skipped'))).toBe('none');
  });

  it('ask for acknowledgement of warnings and checks that did not run', () => {
    expect(needsAcknowledgement(check('a', 'warning'))).toBe(true);
    expect(needsAcknowledgement(check('a', 'skipped'))).toBe(true);
    expect(needsAcknowledgement(check('a', 'error'))).toBe(false);
    const draft = { acknowledgements: [{ kind: 'a', finding: 'a-finding' }] } as unknown as SourceDraft;
    expect(isAcknowledged(draft, check('a', 'warning'))).toBe(true);
    expect(isAcknowledged(draft, check('b', 'warning'))).toBe(false);
  });

  it('offer a fix only for failed staging writes of engines with a shared folder', () => {
    const checks = [check('core.connection', 'ok'), check('core.server-write-access', 'error')];
    expect(fixableCheck(checks, sqlServer)?.kind).toBe('core.server-write-access');
    expect(fixableCheck(checks, postgres)).toBeNull();
    expect(fixableCheck([check('core.server-write-access', 'ok')], sqlServer)).toBeNull();
  });
});

describe('staging paths and route', () => {
  it('join the default staging folder with the separator of the server', () => {
    expect(joinPath('D:\\Laganor\\staging\\', 'erp', true)).toBe('D:\\Laganor\\staging\\erp');
    expect(joinPath('/var/lib/laganor/staging', 'erp', false)).toBe('/var/lib/laganor/staging/erp');
    expect(joinPath('C:/Users/dev/home\\staging', 'warehouse', true)).toBe('C:\\Users\\dev\\home\\staging\\warehouse');
    expect(stagingDefault(null, 'erp')).toBe('');
  });

  it('move the folder on the database server along with the shared folder that holds it', () => {
    expect(moveShareFolder('C:\\LaganorStaging\\erp', 'C:\\LaganorStaging', 'E:\\Laganor')).toBe('E:\\Laganor\\erp');
    expect(moveShareFolder('c:\\laganorstaging\\erp\\', 'C:\\LaganorStaging\\', 'E:\\Laganor\\')).toBe('E:\\Laganor\\erp');
    expect(moveShareFolder('C:\\LaganorStaging', 'C:\\LaganorStaging', 'E:\\Laganor')).toBe('E:\\Laganor');
    expect(moveShareFolder('D:\\Backups\\erp', 'C:\\LaganorStaging', 'E:\\Laganor')).toBe('D:\\Backups\\erp');
    expect(moveShareFolder('C:\\LaganorStagingOld\\erp', 'C:\\LaganorStaging', 'E:\\Laganor')).toBe('C:\\LaganorStagingOld\\erp');
    expect(moveShareFolder('C:\\LaganorStaging\\erp', 'C:\\LaganorStaging', ' ')).toBe('C:\\LaganorStaging\\erp');
  });

  it('route the add-source page', () => {
    expect(matchRoute('/add-source')).toEqual({ name: 'add-source' });
    expect(hrefFor({ name: 'add-source' })).toBe('/add-source');
  });
});

describe('editing a saved source', () => {
  const draft = {
    engine: 'sqlserver',
    name: 'ERP production',
    effectiveId: 'erp-production',
    connection: { host: 'erp-sql-01', port: 1433, userName: null, connectTimeoutSeconds: 15 },
    signIn: 'service-account',
    encrypt: true,
    acceptUnverifiedCertificate: false,
    certificateAuthorityPath: null,
    databases: { mode: 'explicit-list', include: ['Billing', 'master'], exclude: [], includeSystemDatabases: true },
    stagingDirectory: 'D:/staging/erp',
    serverStagingDirectory: null
  } as unknown as SourceDraft;

  it('fills the form from the saved source with the identifier fixed', () => {
    const form = formFromDraft(draft);
    expect([form.engine, form.name, form.identifier, form.identifierEdited, form.host, form.port, form.portEdited, form.signIn, form.userName, form.password]).toEqual([
      'sqlserver',
      'ERP production',
      'erp-production',
      true,
      'erp-sql-01',
      '1433',
      true,
      'service-account',
      '',
      ''
    ]);
    expect([form.scope, form.picked, form.excluded, form.includeSystem, form.stagingAgent, form.stagingServer]).toEqual(['explicit-list', ['Billing', 'master'], [], true, 'D:/staging/erp', '']);
  });

  it('never lists a system database twice when the selection goes back to the server', () => {
    const databases = [
      { name: 'Billing', system: false },
      { name: 'master', system: true }
    ] as unknown as DraftDatabase[];
    const request = toRequest(formFromDraft(draft), null, databases);
    expect(request.databases).toEqual({ mode: 'explicit-list', include: ['Billing', 'master'], exclude: [], includeSystemDatabases: true });
    const withoutSystem = toRequest({ ...formFromDraft(draft), includeSystem: false }, null, databases);
    expect(withoutSystem.databases?.include).toEqual(['Billing']);
  });

  it('opens edit pages under the source and the target', () => {
    expect(matchRoute('/sources/erp-production/edit')).toEqual({ name: 'edit-source', id: 'erp-production' });
    expect(matchRoute('/storage-targets/offsite-s3/edit')).toEqual({ name: 'edit-target', id: 'offsite-s3' });
    expect(hrefFor({ name: 'edit-source', id: 'a b' })).toBe('/sources/a%20b/edit');
    expect(hrefFor({ name: 'edit-target', id: 'vault' })).toBe('/storage-targets/vault/edit');
    expect(matchRoute('/storage-targets/vault/other')).toEqual({ name: 'not-found', path: '/storage-targets/vault/other' });
  });
});
