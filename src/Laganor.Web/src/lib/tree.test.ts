import { describe, expect, it } from 'vitest';
import type { Engine, Key, Overview, OverviewWarning, Source, SourceOverview, StorageTarget } from './api/types';
import { buildTree, flatten, type TreeInput, type TreeNode, type TreeText } from './tree';
import { keyTone, severityTone, sourceTone, subjectKindOf, targetTone, worst } from './tone';

const engine = (id: string): Engine => ({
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
  supportsEncryptionChoice: false,
  certificateAuthoritySetting: null,
  certificateAuthorityRequiredForVerification: false,
  databaseDetailLabel: null,
  passwordSignInLabel: null
});

const source = (id: string, engineId: string, name: string, enabled = true): Source => ({
  id,
  name,
  enabled,
  engine: engineId,
  connection: { host: 'db.example', port: 5432, userName: 'backup', connectTimeoutSeconds: 15 },
  engineSettings: {},
  databases: { mode: 'all-user-databases', include: [], exclude: [], includeSystemDatabases: false },
  stagingDirectory: null,
  serverStagingDirectory: null,
  storagePrefix: null,
  storageTargets: [],
  secrets: [{ name: 'password', set: true }],
  createdUtc: '2026-11-01T00:00:00Z',
  updatedUtc: '2026-11-01T00:00:00Z',
  version: 1
});

const target = (id: string, name: string, enabled = true): StorageTarget => ({
  id,
  name,
  kind: 's3',
  enabled,
  settings: {},
  retention: null,
  bandwidthLimitBytesPerSecond: null,
  bandwidthWindow: null,
  retry: { maxAttempts: 3, initialDelaySeconds: 1, maxDelaySeconds: 30 },
  secrets: [],
  diagnostics: [],
  createdUtc: '2026-11-01T00:00:00Z',
  updatedUtc: '2026-11-01T00:00:00Z',
  version: 1
});

const key = (id: string, state: string, createdUtc: string): Key => ({
  id,
  state,
  createdUtc,
  artifacts: 4,
  escrow: { exportedUtc: null, exportedBy: null, confirmedUtc: null, confirmedBy: null }
});

const sourceOverview = (id: string, running = false): SourceOverview => ({
  id,
  name: id,
  engine: 'postgresql',
  enabled: true,
  running,
  backupKinds: [],
  nextRunUtc: null,
  exposureSeconds: null,
  artifacts: 0,
  storedPlaintextBytes: 0,
  untracked: []
});

const warning = (code: string, severity: OverviewWarning['severity'], subject: string | null): OverviewWarning => ({ code, severity, message: code, subject });

const overview: Overview = {
  generatedUtc: '2026-12-01T14:00:00Z',
  sources: [sourceOverview('erp'), sourceOverview('crm', true), sourceOverview('shop'), sourceOverview('wh')],
  targets: [
    { id: 'archive', name: 'Archive S3', kind: 's3', enabled: true, committedCopies: 3, failedCopies: 0, missingCopies: 1, storedBytes: 2_638_827_906_662 },
    { id: 'nas', name: 'NAS share', kind: 'filesystem', enabled: true, committedCopies: 4, failedCopies: 0, missingCopies: 0, storedBytes: 687_194_767_360 }
  ],
  keys: { keyringAvailable: true, activeKeyId: 'aaaa-bbbb-cccc-dddd', keys: 2, unconfirmedEscrow: ['aaaa-bbbb-cccc-dddd'] },
  warnings: [
    warning('overview.last-run-failed', 'error', 'shop'),
    warning('overview.source-never-succeeded', 'warning', 'wh'),
    warning('overview.copies-missing', 'error', 'archive'),
    warning('overview.escrow-unconfirmed', 'warning', 'aaaa-bbbb-cccc-dddd'),
    warning('overview.schedule-disabled', 'warning', null)
  ],
  untracked: []
};

const text: TreeText = {
  engineName: (id) => ({ sqlserver: 'SQL Server', postgresql: 'PostgreSQL', mysql: 'MySQL' })[id] ?? id,
  keyState: (state) => state,
  toneText: (tone) => tone,
  bytes: (value) => `${value} B`,
  disabled: 'disabled',
  storageTargets: 'Storage targets',
  encryptionKeys: 'Encryption keys',
  administration: 'Administration',
  system: 'System',
  users: 'Users and roles',
  notifications: 'Notifications',
  secretSources: 'Secret sources',
  audit: 'Audit log'
};

const input: TreeInput = {
  hostName: 'backup-01',
  engines: [engine('sqlserver'), engine('postgresql'), engine('mysql')],
  sources: [source('erp', 'sqlserver', 'ERP production'), source('crm', 'sqlserver', 'CRM'), source('shop', 'mysql', 'Web shop'), source('wh', 'postgresql', 'Warehouse'), source('old', 'postgresql', 'Old', false)],
  targets: [target('nas', 'NAS share'), target('archive', 'Archive S3'), target('cold', 'Cold', false)],
  keys: [key('1111-2222-3333-4444', 'retired', '2026-01-01T00:00:00Z'), key('aaaa-bbbb-cccc-dddd', 'active', '2026-06-01T00:00:00Z')],
  users: 5,
  notifications: [],
  secretSources: null,
  audit: true,
  overview
};

function find(node: TreeNode, id: string): TreeNode | undefined {
  return node.id === id ? node : node.children.map((child) => find(child, id)).find((found) => found !== undefined);
}

describe('tone rules', () => {
  it('map severities and pick the most important signal', () => {
    expect(severityTone('error')).toBe('bad');
    expect(severityTone('warning')).toBe('warn');
    expect(severityTone('information')).toBe('none');
    expect(worst(['warn', 'run', 'calm'], 'calm')).toBe('run');
    expect(worst(['run', 'bad'], 'calm')).toBe('bad');
    expect(worst([], 'calm')).toBe('calm');
  });

  it('know which warnings concern which object', () => {
    expect(subjectKindOf('overview.last-run-failed')).toBe('source');
    expect(subjectKindOf('overview.copies-failed')).toBe('target');
    expect(subjectKindOf('overview.escrow-unconfirmed')).toBe('key');
    expect(subjectKindOf('overview.schedule-disabled')).toBeNull();
  });

  it('give sources, targets and keys their tone from the overview', () => {
    const warnings = overview.warnings;
    expect(sourceTone('erp', overview.sources[0], warnings)).toBe('calm');
    expect(sourceTone('crm', overview.sources[1], warnings)).toBe('run');
    expect(sourceTone('shop', overview.sources[2], warnings)).toBe('bad');
    expect(sourceTone('wh', overview.sources[3], warnings)).toBe('warn');
    expect(sourceTone('shop', { ...sourceOverview('shop'), running: true }, warnings)).toBe('bad');
    expect(targetTone('archive', warnings)).toBe('bad');
    expect(targetTone('nas', warnings)).toBe('calm');
    expect(targetTone('nas', [warning('overview.copies-failed', 'warning', 'nas')])).toBe('warn');
    expect(keyTone('aaaa-bbbb-cccc-dddd', true, warnings)).toBe('warn');
    expect(keyTone('1111-2222-3333-4444', false, warnings)).toBe('none');
  });
});

describe('inventory tree', () => {
  const root = buildTree(input, text);

  it('starts at the host and has one group per engine with sources', () => {
    expect(root.label).toBe('backup-01');
    expect(root.href).toBe('/');
    expect(root.children.map((child) => child.label)).toEqual(['SQL Server', 'PostgreSQL', 'MySQL', 'Storage targets', 'Encryption keys', 'Administration']);
    expect(find(root, 'engine:sqlserver')?.children.map((child) => child.label)).toEqual(['CRM', 'ERP production']);
    expect(find(root, 'engine:sqlserver')?.meta).toBe('2');
    expect(find(root, 'engine:postgresql')?.meta).toBe('2');
  });

  it('leaves out engines without sources and keeps sources of unknown engines', () => {
    const tree = buildTree({ ...input, sources: [source('x', 'oracle', 'X')], engines: [engine('sqlserver')] }, text);
    expect(tree.children.map((child) => child.id)).toEqual(['engine:oracle', 'targets', 'keys', 'administration']);
  });

  it('shows state as colour and text together', () => {
    expect(find(root, 'source:shop')).toMatchObject({ tone: 'bad', meta: 'bad', metaTone: 'bad', href: '/sources/shop' });
    expect(find(root, 'source:crm')).toMatchObject({ tone: 'run', meta: 'run' });
    expect(find(root, 'source:wh')).toMatchObject({ tone: 'warn', meta: 'warn' });
    expect(find(root, 'source:erp')).toMatchObject({ tone: 'calm', meta: '' });
    expect(find(root, 'source:old')).toMatchObject({ tone: 'calm', meta: 'disabled', metaTone: 'none' });
  });

  it('lists storage targets with their stored size', () => {
    const targets = find(root, 'targets');
    expect(targets?.children.map((child) => child.label)).toEqual(['Archive S3', 'Cold', 'NAS share']);
    expect(find(root, 'target:nas')).toMatchObject({ tone: 'calm', meta: '687194767360 B', href: '/storage-targets/nas' });
    expect(find(root, 'target:archive')).toMatchObject({ tone: 'bad', meta: 'bad' });
    expect(find(root, 'target:cold')).toMatchObject({ meta: 'disabled' });
  });

  it('lists keys with the active key first', () => {
    expect(find(root, 'keys')?.children.map((child) => child.label)).toEqual(['aaaa-bbbb (active)', '1111-2222 (retired)']);
    expect(find(root, 'key:aaaa-bbbb-cccc-dddd')).toMatchObject({ tone: 'warn', href: '/keys/aaaa-bbbb-cccc-dddd' });
    expect(find(root, 'keys')?.href).toBe('/keys');
  });

  it('lists users and roles with the number of users for administrators', () => {
    expect(find(root, 'administration')?.children.map((child) => child.id)).toEqual(['users', 'notifications', 'system', 'audit']);
    expect(find(root, 'users')).toMatchObject({ meta: '5', href: '/administration/users' });
  });

  it('lists notifications with the number of channels and marks a channel whose last message failed', () => {
    const failing = [{ enabled: true, lastDelivery: { outcome: 'failed' } }, { enabled: true, lastDelivery: null }] as unknown as TreeInput['notifications'];

    expect(find(root, 'notifications')).toMatchObject({ meta: '0', tone: 'none', href: '/administration/notifications' });
    expect(find(buildTree({ ...input, notifications: failing }, text), 'notifications')).toMatchObject({ meta: 'warn', tone: 'warn', metaTone: 'warn' });
    expect(find(buildTree({ ...input, notifications: null }, text), 'notifications')).toBeUndefined();
    expect(find(buildTree(input, text), 'secret-sources')).toBeUndefined();
    expect(find(buildTree({ ...input, secretSources: [] }, text), 'secret-sources')).toMatchObject({ meta: '0', tone: 'none', href: '/administration/secret-sources' });
  });

  it('hides the keys group and users when they are not readable', () => {
    const tree = buildTree({ ...input, keys: null, users: null, audit: false }, text);
    expect(find(tree, 'keys')).toBeUndefined();
    expect(find(tree, 'users')).toBeUndefined();
    expect(find(tree, 'audit')).toBeUndefined();
    expect(find(tree, 'system')?.href).toBe('/administration/system');
    expect(find(root, 'audit')?.href).toBe('/administration/audit');
  });

  it('builds without overview data', () => {
    const tree = buildTree({ ...input, overview: null }, text);
    expect(find(tree, 'source:shop')).toMatchObject({ tone: 'calm' });
    expect(find(tree, 'target:nas')?.meta).toBe('');
  });

  it('flattens with levels, positions and collapsed groups', () => {
    const all = flatten(root, new Set());
    expect(all[0]).toMatchObject({ level: 0, expandable: true, expanded: true, position: 1, setSize: 1 });
    const crm = all.find((row) => row.node.id === 'source:crm');
    expect(crm).toMatchObject({ level: 2, parentId: 'engine:sqlserver', position: 1, setSize: 2, expandable: false });

    const collapsed = flatten(root, new Set(['engine:sqlserver']));
    expect(collapsed.find((row) => row.node.id === 'engine:sqlserver')?.expanded).toBe(false);
    expect(collapsed.some((row) => row.node.id === 'source:crm')).toBe(false);
  });

  it('filters by label and keeps the path to every match', () => {
    const rows = flatten(root, new Set(['engine:sqlserver']), 'erp');
    expect(rows.map((row) => row.node.id)).toEqual(['host', 'engine:sqlserver', 'source:erp']);
    const groups = flatten(root, new Set(), 'storage');
    expect(groups.map((row) => row.node.id)).toEqual(['host', 'targets', 'target:archive', 'target:cold', 'target:nas']);
    expect(flatten(root, new Set(), 'nothing matches')).toEqual([]);
  });

  it('filters Turkish text with Turkish case rules', () => {
    const tree = buildTree({ ...input, sources: [source('i', 'sqlserver', '\u0130stanbul')] }, text);
    expect(flatten(tree, new Set(), 'istanbul', 'tr').map((row) => row.node.id)).toContain('source:i');
  });
});
