import type { Role, SsoRoleMapping, SsoSettings, SsoSettingsRequest } from './api/types';

export type SsoStepId = 'register' | 'connect' | 'people' | 'switch';
export type SsoStepState = 'done' | 'open' | 'later';
export type PasswordSignIn = 'everyone' | 'administrators' | 'nobody';
export type RoleSource = 'provider' | 'laganor';

export const ssoSteps: readonly SsoStepId[] = ['register', 'connect', 'people', 'switch'];
export const passwordModes: readonly PasswordSignIn[] = ['everyone', 'administrators', 'nobody'];
export const roleSources: readonly RoleSource[] = ['provider', 'laganor'];

export interface MappingRow {
  group: string;
  role: Role;
}

export interface SsoForm {
  issuer: string;
  clientId: string;
  clientSecret: string;
  scopes: string;
  userNameClaim: string;
  displayNameClaim: string;
  groupsClaim: string;
  roleSource: RoleSource;
  defaultRole: Role | null;
  mappings: MappingRow[];
  createUsers: boolean;
  displayName: string;
  passwordSignIn: PasswordSignIn;
  enabled: boolean;
}

export function formOf(settings: SsoSettings): SsoForm {
  return {
    issuer: settings.issuer,
    clientId: settings.clientId,
    clientSecret: '',
    scopes: settings.scopes,
    userNameClaim: settings.userNameClaim,
    displayNameClaim: settings.displayNameClaim,
    groupsClaim: settings.groupsClaim,
    roleSource: settings.roleSource === 'laganor' ? 'laganor' : 'provider',
    defaultRole: settings.defaultRole ?? null,
    mappings: settings.roleMappings.map((mapping) => ({ group: mapping.group, role: mapping.role })),
    createUsers: settings.createUsers,
    displayName: settings.displayName,
    passwordSignIn: passwordModes.includes(settings.passwordSignIn as PasswordSignIn) ? (settings.passwordSignIn as PasswordSignIn) : 'everyone',
    enabled: settings.enabled
  };
}

export function secretIsSet(settings: SsoSettings): boolean {
  return settings.secrets.some((secret) => secret.set);
}

export function connected(settings: SsoSettings): boolean {
  return settings.issuer.trim() !== '' && settings.clientId.trim() !== '';
}

export function peopleReady(settings: Pick<SsoSettings, 'roleSource' | 'roleMappings' | 'defaultRole'>): boolean {
  return settings.roleSource === 'laganor' ? settings.defaultRole != null || settings.roleMappings.length > 0 : settings.roleMappings.length > 0;
}

export function stepStates(settings: SsoSettings, registered: boolean): Record<SsoStepId, SsoStepState> {
  const done: Record<SsoStepId, boolean> = {
    register: registered || connected(settings),
    connect: connected(settings),
    people: connected(settings) && peopleReady(settings),
    switch: settings.enabled
  };
  let open = false;
  const states = {} as Record<SsoStepId, SsoStepState>;
  for (const step of ssoSteps) {
    if (done[step] && !open) {
      states[step] = 'done';
    } else if (!open) {
      states[step] = 'open';
      open = true;
    } else {
      states[step] = 'later';
    }
  }
  return states;
}

export interface MappingIssue {
  index: number;
  key: 'groupRequired' | 'groupDuplicate';
}

export function mappingIssues(mappings: readonly MappingRow[]): MappingIssue[] {
  const issues: MappingIssue[] = [];
  const seen = new Set<string>();
  mappings.forEach((mapping, index) => {
    const group = mapping.group.trim();
    if (group === '') {
      issues.push({ index, key: 'groupRequired' });
    } else if (seen.has(group)) {
      issues.push({ index, key: 'groupDuplicate' });
    }
    seen.add(group);
  });
  return issues;
}

export function peopleIssue(form: Pick<SsoForm, 'roleSource' | 'mappings' | 'defaultRole'>): 'mappingRequired' | 'defaultRoleRequired' | null {
  if (form.roleSource === 'provider' && form.mappings.length === 0) {
    return 'mappingRequired';
  }
  if (form.roleSource === 'laganor' && form.mappings.length === 0 && form.defaultRole === null) {
    return 'defaultRoleRequired';
  }
  return null;
}

export function connectionRequest(form: SsoForm): SsoSettingsRequest {
  const request: SsoSettingsRequest = { issuer: form.issuer.trim(), clientId: form.clientId.trim(), scopes: form.scopes.trim() };
  if (form.clientSecret !== '') {
    request.secrets = { 'client-secret': form.clientSecret };
  }
  return request;
}

export function peopleRequest(form: SsoForm): SsoSettingsRequest {
  return {
    userNameClaim: form.userNameClaim.trim(),
    displayNameClaim: form.displayNameClaim.trim(),
    groupsClaim: form.groupsClaim.trim(),
    roleSource: form.roleSource,
    roleMappings: form.mappings.map((mapping): SsoRoleMapping => ({ group: mapping.group.trim(), role: mapping.role })),
    createUsers: form.createUsers,
    ...(form.defaultRole === null ? { clearDefaultRole: true } : { defaultRole: form.defaultRole })
  };
}

export function switchRequest(form: SsoForm): SsoSettingsRequest {
  return { displayName: form.displayName.trim(), passwordSignIn: form.passwordSignIn, enabled: form.enabled };
}

export function keepsAdministrators(mode: string): boolean {
  return mode !== 'nobody';
}

export function afterAdministratorSwitch(current: string, keep: boolean): PasswordSignIn {
  if (!keep) {
    return 'nobody';
  }
  return current === 'everyone' ? 'everyone' : 'administrators';
}

export function safeReturnTo(value: string | null): string {
  if (value === null || value === '' || !value.startsWith('/') || value.startsWith('/' + '/') || value.startsWith('/\\') || value.startsWith('/api/') || value.startsWith('/sign-in')) {
    return '/';
  }
  return value;
}

export const ssoErrorCodes: readonly string[] = [
  'sso.not-enabled',
  'sso.state-invalid',
  'sso.provider-error',
  'sso.provider-unreachable',
  'sso.discovery-invalid',
  'sso.issuer-mismatch',
  'sso.token-rejected',
  'sso.token-invalid',
  'sso.user-name-missing',
  'sso.user-name-invalid',
  'sso.user-name-taken',
  'sso.user-not-provisioned',
  'sso.no-role',
  'sso.user-disabled',
  'sso.role-change-refused'
];

export function knownSsoError(code: string | null): string | null {
  return code !== null && ssoErrorCodes.includes(code) ? code : null;
}
