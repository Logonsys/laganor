import type { DraftDatabase, Engine, ExternalSecretReference, PreflightCheck, SignInMode, SourceDraft, SourceDraftRequest } from './api/types';
import { choiceOf, referenceRequest, type SecretChoice } from './secretSources';
import type { FieldIssue } from './setup';

export type Scope = 'all-user-databases' | 'explicit-list';
export type CheckTone = 'calm' | 'warn' | 'bad' | 'none';

export const maxIdentifierLength = 32;
export const fallbackIdentifier = 'server';

export interface SourceForm {
  engine: string;
  name: string;
  identifier: string;
  identifierEdited: boolean;
  host: string;
  port: string;
  portEdited: boolean;
  signIn: SignInMode;
  userName: string;
  password: string;
  secret: SecretChoice;
  encrypt: boolean;
  acceptUnverified: boolean;
  certificateAuthorityPath: string;
  scope: Scope;
  picked: string[];
  excluded: string[];
  includeSystem: boolean;
  stagingAgent: string;
  stagingServer: string;
  stagingEdited: boolean;
}

export function emptyForm(engine: Engine | null): SourceForm {
  const form: SourceForm = {
    engine: '',
    name: '',
    identifier: '',
    identifierEdited: false,
    host: '',
    port: '',
    portEdited: false,
    signIn: 'password',
    userName: '',
    password: '',
    secret: choiceOf(null),
    encrypt: true,
    acceptUnverified: false,
    certificateAuthorityPath: '',
    scope: 'all-user-databases',
    picked: [],
    excluded: [],
    includeSystem: false,
    stagingAgent: '',
    stagingServer: '',
    stagingEdited: false
  };
  return engine === null ? form : withEngine(form, engine);
}

export function withEngine(form: SourceForm, engine: Engine): SourceForm {
  const signIn = form.engine === engine.id && engine.signInModes.includes(form.signIn) ? form.signIn : (engine.signInModes[0] ?? 'password');
  return {
    ...form,
    engine: engine.id,
    signIn,
    port: form.portEdited ? form.port : engine.defaultPort == null ? '' : String(engine.defaultPort),
    picked: [],
    excluded: [],
    stagingServer: engine.requiresSharedStaging ? form.stagingServer : ''
  };
}

export function deriveIdentifier(name: string, existing: readonly string[]): string {
  const taken = new Set(existing.map((id) => id.toLowerCase()));
  let base = '';
  for (const character of name.trim().normalize('NFKD')) {
    if (/\p{M}/u.test(character)) {
      continue;
    }
    const lower = character.toLowerCase();
    if (/^[a-z0-9]$/.test(lower)) {
      base += lower;
    } else if (base.length > 0 && !base.endsWith('-')) {
      base += '-';
    }
  }
  base = trimHyphens(base);
  if (base.length > maxIdentifierLength) {
    base = trimHyphens(base.slice(0, maxIdentifierLength));
  }
  if (base === '') {
    base = fallbackIdentifier;
  }
  let id = base;
  for (let suffix = 2; taken.has(id); suffix++) {
    id = `${base}-${suffix}`;
  }
  return id;
}

function trimHyphens(value: string): string {
  return value.replace(/^-+|-+$/g, '');
}

export function identifierProblem(id: string, existing: readonly string[]): 'required' | 'invalid' | 'too-long' | 'taken' | null {
  if (id === '') {
    return 'required';
  }
  if (id.length > maxIdentifierLength) {
    return 'too-long';
  }
  if (!/^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/.test(id)) {
    return 'invalid';
  }
  return existing.some((other) => other.toLowerCase() === id) ? 'taken' : null;
}

export function effectiveIdentifier(form: SourceForm, existing: readonly string[]): string {
  return form.identifierEdited ? form.identifier.trim() : deriveIdentifier(form.name, existing);
}

export function userDatabases(databases: readonly DraftDatabase[]): DraftDatabase[] {
  return databases.filter((database) => !database.system);
}

export function systemDatabases(databases: readonly DraftDatabase[]): DraftDatabase[] {
  return databases.filter((database) => database.system);
}

export function isSelected(form: SourceForm, database: DraftDatabase): boolean {
  if (database.system) {
    return form.includeSystem;
  }
  return form.scope === 'explicit-list' ? form.picked.includes(database.name) : !form.excluded.includes(database.name);
}

export function toggleDatabase(form: SourceForm, name: string, on: boolean): SourceForm {
  if (form.scope === 'explicit-list') {
    const picked = form.picked.filter((item) => item !== name);
    return { ...form, picked: on ? [...picked, name] : picked };
  }
  const excluded = form.excluded.filter((item) => item !== name);
  return { ...form, excluded: on ? excluded : [...excluded, name] };
}

export function setAllDatabases(form: SourceForm, on: boolean, databases: readonly DraftDatabase[]): SourceForm {
  const names = userDatabases(databases).map((database) => database.name);
  if (form.scope === 'explicit-list') {
    return { ...form, picked: on ? names : [] };
  }
  return on ? { ...form, excluded: [] } : { ...form, scope: 'explicit-list', picked: [], excluded: [] };
}

export function changeScope(form: SourceForm, scope: Scope, databases: readonly DraftDatabase[]): SourceForm {
  if (scope === form.scope) {
    return form;
  }
  if (scope === 'explicit-list') {
    return { ...form, scope, picked: userDatabases(databases).filter((database) => !form.excluded.includes(database.name)).map((d) => d.name), excluded: [] };
  }
  return { ...form, scope, excluded: userDatabases(databases).filter((database) => !form.picked.includes(database.name)).map((d) => d.name), picked: [] };
}

export function selectionCounts(form: SourceForm, databases: readonly DraftDatabase[]): { found: number; selected: number } {
  return { found: databases.length, selected: databases.filter((database) => isSelected(form, database)).length };
}

export function formFromDraft(draft: SourceDraft): SourceForm {
  return {
    engine: draft.engine,
    name: draft.name,
    identifier: draft.effectiveId,
    identifierEdited: true,
    host: draft.connection.host,
    port: draft.connection.port == null ? '' : String(draft.connection.port),
    portEdited: true,
    signIn: draft.signIn,
    userName: draft.connection.userName ?? '',
    password: '',
    secret: choiceOf(draft.passwordReference),
    encrypt: draft.encrypt,
    acceptUnverified: draft.acceptUnverifiedCertificate,
    certificateAuthorityPath: draft.certificateAuthorityPath ?? '',
    scope: draft.databases.mode,
    picked: draft.databases.mode === 'explicit-list' ? [...draft.databases.include] : [],
    excluded: draft.databases.mode === 'explicit-list' ? [] : [...draft.databases.exclude],
    includeSystem: draft.databases.includeSystemDatabases,
    stagingAgent: draft.stagingDirectory,
    stagingServer: draft.serverStagingDirectory ?? '',
    stagingEdited: draft.serverStagingDirectory != null
  };
}

export function toRequest(form: SourceForm, engine: Engine | null, databases: readonly DraftDatabase[]): SourceDraftRequest {
  const port = form.port.trim() === '' ? null : Number(form.port.trim());
  const system = systemDatabases(databases).map((database) => database.name);
  const picked = form.picked.filter((name) => !system.includes(name));
  const request: SourceDraftRequest = {
    engine: form.engine,
    name: form.name.trim(),
    id: form.identifierEdited ? form.identifier.trim() : null,
    connection: { host: form.host.trim(), port: port !== null && Number.isInteger(port) ? port : null, userName: form.signIn === 'password' ? form.userName.trim() : null },
    signIn: form.signIn,
    encrypt: form.encrypt,
    acceptUnverifiedCertificate: form.acceptUnverified,
    certificateAuthorityPath: form.certificateAuthorityPath.trim() === '' ? null : form.certificateAuthorityPath.trim(),
    databases:
      form.scope === 'explicit-list'
        ? { mode: 'explicit-list', include: [...picked, ...(form.includeSystem ? system : [])], exclude: [], includeSystemDatabases: form.includeSystem }
        : { mode: 'all-user-databases', include: [], exclude: [...form.excluded], includeSystemDatabases: form.includeSystem },
    stagingDirectory: form.stagingAgent.trim() === '' ? null : form.stagingAgent.trim(),
    serverStagingDirectory: engine?.requiresSharedStaging && form.stagingServer.trim() !== '' ? form.stagingServer.trim() : null
  };
  if (form.signIn === 'password' && form.secret.mode === 'external') {
    const reference = referenceRequest(form.secret);
    if (reference !== null) {
      request.secretReferences = { password: reference };
    }
  } else if (form.password !== '') {
    request.password = form.password;
  }
  return request;
}

export const passwordReferenceField = 'secretReferences.password';

export function passwordChoiceIssues(form: SourceForm, current: ExternalSecretReference | null | undefined, t: (key: string) => string): FieldIssue[] {
  if (form.signIn !== 'password') {
    return [];
  }
  if (form.secret.mode === 'stored') {
    return current != null && form.password === '' ? [{ field: passwordReferenceField, text: t('secretChoice.enterValue') }] : [];
  }
  if (form.secret.sourceId === '') {
    return [{ field: `${passwordReferenceField}.sourceId`, text: t('secretChoice.sourceRequired') }];
  }
  return form.secret.path.trim() === '' ? [{ field: `${passwordReferenceField}.path`, text: t('secretChoice.pathRequired') }] : [];
}

export function snapshot(request: SourceDraftRequest): string {
  const { password, ...rest } = request;
  return JSON.stringify(rest) + (password === undefined || password === null ? '' : '\u0000password');
}

export function isDirty(form: SourceForm, initial: SourceForm): boolean {
  return JSON.stringify({ ...form, port: form.portEdited ? form.port : '' }) !== JSON.stringify({ ...initial, engine: form.engine, port: '', signIn: form.signIn });
}

export function checkTone(check: Pick<PreflightCheck, 'status'>): CheckTone {
  switch (check.status) {
    case 'error':
      return 'bad';
    case 'warning':
      return 'warn';
    case 'skipped':
      return 'none';
    default:
      return 'calm';
  }
}

export function needsAcknowledgement(check: Pick<PreflightCheck, 'status'>): boolean {
  return check.status === 'warning' || check.status === 'skipped';
}

export function isAcknowledged(draft: SourceDraft | null, check: Pick<PreflightCheck, 'kind' | 'finding'>): boolean {
  return draft?.acknowledgements.some((item) => item.kind === check.kind && item.finding === check.finding) ?? false;
}

export const fixableKinds: readonly string[] = ['core.server-write-access', 'core.server-file-readable'];

export function fixableCheck(checks: readonly PreflightCheck[], engine: Engine | null): PreflightCheck | null {
  if (engine === null || !engine.requiresSharedStaging) {
    return null;
  }
  return checks.find((check) => check.status === 'error' && fixableKinds.includes(check.kind)) ?? null;
}

export function stateKey(state: string | null | undefined): string {
  return (state ?? '').trim().toLowerCase().replace(/_/g, '-');
}
