import { describe, expect, it } from 'vitest';
import type { SecretSource, SecretSourceKind } from './api/types';
import {

  choiceIssues,
  choiceOf,
  externalState,
  fieldVisible,
  newSourceForm,
  referenceRequest,
  referenceText,
  sameChoice,
  sourceFormIssues,
  sourceFormOf,
  sourceLocation,
  sourceRequestOf
} from './secretSources';

const vaultAddress = ['https:', '', 'vault.corp.example'].join('/');

const t = (key: string, params?: Record<string, string | number>): string => (params === undefined ? key : `${key} ${JSON.stringify(params)}`);

const vault: SecretSourceKind = {
  kind: 'hashicorp-vault',
  pathHasVersion: false,
  fieldRequired: true,
  fields: [
    { name: 'address', kind: 'url', required: true, default: null, choices: [], secret: false, advanced: false, visibleWhen: null },
    { name: 'mount', kind: 'text', required: false, default: 'secret', choices: [], secret: false, advanced: false, visibleWhen: null },
    { name: 'auth', kind: 'choice', required: false, default: 'token', choices: ['token', 'approle'], secret: false, advanced: false, visibleWhen: null },
    { name: 'token', kind: 'secret', required: true, default: null, choices: [], secret: true, advanced: false, visibleWhen: 'auth=token' },
    { name: 'roleId', kind: 'text', required: true, default: null, choices: [], secret: false, advanced: false, visibleWhen: 'auth=approle' },
    { name: 'secretId', kind: 'secret', required: true, default: null, choices: [], secret: true, advanced: false, visibleWhen: 'auth=approle' }
  ]
};

const aws: SecretSourceKind = { kind: 'aws-secrets-manager', pathHasVersion: false, fieldRequired: false, fields: [] };

const options = { defaultRefreshMinutes: 15, defaultMaxStaleHours: 24, minRefreshMinutes: 1, maxRefreshMinutes: 1440, maxMaxStaleHours: 720 };

function source(id: string, kind: string, settings: Record<string, unknown> = {}): SecretSource {
  return {
    id,
    name: id,
    kind,
    enabled: true,
    refreshMinutes: 30,
    maxStaleHours: 12,
    settings: settings as SecretSource['settings'],
    secrets: [],
    references: 0,
    createdUtc: '2026-12-04T09:00:00Z',
    updatedUtc: '2026-12-04T09:00:00Z',
    version: 3
  };
}

describe('secret source forms', () => {
  it('shows only the fields of the chosen sign-in and falls back to the default choice', () => {
    const form = newSourceForm(vault, options);
    expect(form.values['auth']).toBe('token');
    expect(fieldVisible(vault.fields[3]!, form.values, vault)).toBe(true);
    expect(fieldVisible(vault.fields[4]!, form.values, vault)).toBe(false);
    expect(fieldVisible(vault.fields[3]!, {}, vault)).toBe(true);

    form.values['auth'] = 'approle';
    expect(fieldVisible(vault.fields[3]!, form.values, vault)).toBe(false);
    expect(fieldVisible(vault.fields[5]!, form.values, vault)).toBe(true);
  });

  it('sends settings and secrets of visible fields only and never sends an empty secret', () => {
    const form = newSourceForm(vault, options);
    form.name = ' Corporate vault ';
    form.values['address'] = ' ' + vaultAddress + ' ';
    form.values['token'] = 'hvs.token';
    form.values['roleId'] = 'left-over';

    const request = sourceRequestOf(form, vault);

    expect(request).toEqual({
      name: 'Corporate vault',
      kind: 'hashicorp-vault',
      refreshMinutes: 15,
      maxStaleHours: 24,
      settings: { address: vaultAddress, mount: 'secret', auth: 'token' },
      secrets: { token: 'hvs.token' }
    });

    const edited = sourceFormOf(source('corp', 'hashicorp-vault', { address: vaultAddress, auth: 'token' }), vault);
    const saved = sourceRequestOf(edited, vault);
    expect(saved.kind).toBeNull();
    expect(saved.secrets).toEqual({});
    expect(saved.refreshMinutes).toBe(30);
  });

  it('asks for required values unless a stored secret already covers them and checks the ranges', () => {
    const form = newSourceForm(vault, options);
    form.refreshMinutes = '0';
    form.maxStaleHours = 'x';

    expect(sourceFormIssues(form, vault, [], options, t).map((issue) => issue.field)).toEqual([
      'name',
      'settings.address',
      'secrets.token',
      'refreshMinutes',
      'maxStaleHours'
    ]);
    form.name = 'Vault';
    form.values['address'] = vaultAddress;
    form.refreshMinutes = '15';
    form.maxStaleHours = '0';
    expect(sourceFormIssues(form, vault, ['token'], options, t)).toEqual([]);
  });

  it('names the location of a source from its first address-like setting', () => {
    expect(sourceLocation(source('a', 'aws-secrets-manager', { region: 'eu-central-1' }))).toBe('eu-central-1');
    expect(sourceLocation(source('b', 'hashicorp-vault', { address: vaultAddress, mount: 'kv' }))).toBe(vaultAddress);
    expect(sourceLocation(source('c', 'google-secret-manager', {}))).toBe('');
  });
});

describe('secret choices', () => {
  it('turns a stored reference into a choice and back into a request', () => {
    const choice = choiceOf({ sourceId: 'corp', path: 'app/erp', field: 'password' });
    expect(choice).toEqual({ mode: 'external', sourceId: 'corp', path: 'app/erp', field: 'password' });
    expect(referenceRequest({ ...choice, path: ' app/erp ', field: ' ' })).toEqual({ sourceId: 'corp', path: 'app/erp', field: null });
    expect(referenceRequest(choiceOf(null))).toBeNull();
    expect(sameChoice(choice, { ...choice, path: 'app/erp ' })).toBe(true);
    expect(sameChoice(choice, { ...choice, field: 'user' })).toBe(false);
  });

  it('needs a source, a path and for key-value sources a field', () => {
    const sources = [source('corp', 'hashicorp-vault'), source('aws', 'aws-secrets-manager')];
    const kinds = [vault, aws];

    expect(choiceIssues({ mode: 'external', sourceId: '', path: '', field: '' }, sources, kinds, 'password', t).map((issue) => issue.field)).toEqual(['password.sourceId']);
    expect(choiceIssues({ mode: 'external', sourceId: 'corp', path: '', field: '' }, sources, kinds, 'password', t).map((issue) => issue.field)).toEqual(['password.path', 'password.field']);
    expect(choiceIssues({ mode: 'external', sourceId: 'aws', path: 'prod/erp', field: '' }, sources, kinds, 'password', t)).toEqual([]);
    expect(choiceIssues({ mode: 'stored', sourceId: '', path: '', field: '' }, sources, kinds, 'password', t)).toEqual([]);
  });

  it('tells a usable, a stale and an unavailable secret apart', () => {
    expect(externalState({ available: true, errorCode: null })).toBe('available');
    expect(externalState({ available: true, errorCode: 'secrets.source-unreachable' })).toBe('stale');
    expect(externalState({ available: false, errorCode: 'secrets.access-denied' })).toBe('unavailable');
    expect(referenceText({ path: 'app/erp', field: 'password' })).toBe('app/erp : password');
    expect(referenceText({ path: 'prod/erp', field: null })).toBe('prod/erp');
  });
});
