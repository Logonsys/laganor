import { describe, expect, it } from 'vitest';
import type { SsoSettings } from './api/types';
import { afterAdministratorSwitch, keepsAdministrators, knownSsoError, mappingIssues, peopleIssue, peopleRequest, safeReturnTo, stepStates, formOf } from './sso';

function settings(change: Partial<SsoSettings> = {}): SsoSettings {
  return {
    enabled: false,
    displayName: '',
    issuer: '',
    clientId: '',
    scopes: 'openid profile email',
    userNameClaim: 'preferred_username',
    displayNameClaim: 'name',
    groupsClaim: 'groups',
    roleMappings: [],
    roleSource: 'provider',
    createUsers: true,
    passwordSignIn: 'everyone',
    secrets: [{ name: 'client-secret', set: false }],
    redirectUri: 'x',
    signOutRedirectUri: 'x',
    version: 0,
    ...change
  } as SsoSettings;
}

describe('single sign-on setup', () => {
  it('opens one step at a time and never skips an unfinished step', () => {
    expect(stepStates(settings(), false)).toEqual({ register: 'open', connect: 'later', people: 'later', switch: 'later' });
    expect(stepStates(settings(), true)).toEqual({ register: 'done', connect: 'open', people: 'later', switch: 'later' });
    const linked = settings({ issuer: 'https:' + '/' + '/idp', clientId: 'laganor' });
    expect(stepStates(linked, false)).toEqual({ register: 'done', connect: 'done', people: 'open', switch: 'later' });
    const mapped = { ...linked, roleMappings: [{ group: 'ops', role: 'operator' as const }] };
    expect(stepStates(mapped, false)).toEqual({ register: 'done', connect: 'done', people: 'done', switch: 'open' });
    expect(stepStates({ ...mapped, enabled: true }, false).switch).toBe('done');
    expect(stepStates({ ...linked, enabled: true }, false).people).toBe('open');
  });

  it('asks for a role mapping when roles come from the directory and a default role otherwise', () => {
    expect(peopleIssue({ roleSource: 'provider', mappings: [], defaultRole: 'viewer' })).toBe('mappingRequired');
    expect(peopleIssue({ roleSource: 'laganor', mappings: [], defaultRole: null })).toBe('defaultRoleRequired');
    expect(peopleIssue({ roleSource: 'laganor', mappings: [], defaultRole: 'viewer' })).toBeNull();
    expect(mappingIssues([{ group: 'ops', role: 'operator' }, { group: ' ', role: 'viewer' }, { group: 'ops ', role: 'administrator' }])).toEqual([
      { index: 1, key: 'groupRequired' },
      { index: 2, key: 'groupDuplicate' }
    ]);
    expect(peopleRequest({ ...formOf(settings()), defaultRole: null }).clearDefaultRole).toBe(true);
  });

  it('keeps the third password mode when the switch for local administrators is turned on again', () => {
    expect(keepsAdministrators('everyone')).toBe(true);
    expect(keepsAdministrators('nobody')).toBe(false);
    expect(afterAdministratorSwitch('everyone', true)).toBe('everyone');
    expect(afterAdministratorSwitch('nobody', true)).toBe('administrators');
    expect(afterAdministratorSwitch('administrators', false)).toBe('nobody');
  });

  it('returns only to a page of the console and shows only known errors', () => {
    expect(safeReturnTo('/sources/erp')).toBe('/sources/erp');
    expect(safeReturnTo('/' + '/evil.test')).toBe('/');
    expect(safeReturnTo('/sign-in')).toBe('/');
    expect(safeReturnTo(null)).toBe('/');
    expect(knownSsoError('sso.no-role')).toBe('sso.no-role');
    expect(knownSsoError('<script>')).toBeNull();
  });
});
