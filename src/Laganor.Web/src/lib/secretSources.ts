import type {
  ExternalSecret,
  ExternalSecretReference,
  ExternalSecretReferenceRequest,
  SecretSource,
  SecretSourceField,
  SecretSourceKind,
  SecretSourceOptions,
  SecretSourceRequest
} from './api/types';
import type { FieldIssue } from './setup';

export type Translate = (key: string, params?: Record<string, string | number>) => string;

export interface SourceForm {
  id: string | null;
  kind: string;
  name: string;
  refreshMinutes: string;
  maxStaleHours: string;
  values: Record<string, string>;
  flags: Record<string, boolean>;
}

export type SecretMode = 'stored' | 'external';

export interface SecretChoice {
  mode: SecretMode;
  sourceId: string;
  path: string;
  field: string;
}

export type ExternalState = 'available' | 'stale' | 'unavailable';

const locationSettings: readonly string[] = ['address', 'vaultUrl', 'region', 'project'];

export function sourceFieldKey(field: Pick<SecretSourceField, 'name' | 'secret'>): string {
  return `${field.secret ? 'secrets' : 'settings'}.${field.name}`;
}

export function newSourceForm(kind: SecretSourceKind, options: Pick<SecretSourceOptions, 'defaultRefreshMinutes' | 'defaultMaxStaleHours'>): SourceForm {
  const values: Record<string, string> = {};
  const flags: Record<string, boolean> = {};
  for (const field of kind.fields) {
    if (field.kind === 'switch') {
      flags[field.name] = field.default === 'true';
    } else {
      values[field.name] = field.secret ? '' : (field.default ?? '');
    }
  }
  return {
    id: null,
    kind: kind.kind,
    name: '',
    refreshMinutes: String(options.defaultRefreshMinutes),
    maxStaleHours: String(options.defaultMaxStaleHours),
    values,
    flags
  };
}

export function sourceFormOf(source: SecretSource, kind: SecretSourceKind): SourceForm {
  const settings = source.settings as Record<string, unknown>;
  const values: Record<string, string> = {};
  const flags: Record<string, boolean> = {};
  for (const field of kind.fields) {
    const value = settings[field.name];
    if (field.kind === 'switch') {
      flags[field.name] = value === true;
    } else if (field.secret) {
      values[field.name] = '';
    } else {
      values[field.name] = typeof value === 'string' ? value : (field.default ?? '');
    }
  }
  return {
    id: source.id,
    kind: source.kind,
    name: source.name,
    refreshMinutes: String(source.refreshMinutes),
    maxStaleHours: String(source.maxStaleHours),
    values,
    flags
  };
}

export function fieldVisible(field: Pick<SecretSourceField, 'visibleWhen'>, values: Readonly<Record<string, string>>, kind: SecretSourceKind): boolean {
  const rule = field.visibleWhen;
  if (rule == null) {
    return true;
  }
  const cut = rule.indexOf('=');
  if (cut <= 0) {
    return true;
  }
  const name = rule.slice(0, cut);
  const current = values[name] ?? kind.fields.find((candidate) => candidate.name === name)?.default ?? '';
  return rule.slice(cut + 1).split('|').includes(current);
}

function wholeNumber(text: string): number | null {
  return /^[0-9]{1,5}$/.test(text.trim()) ? Number(text.trim()) : null;
}

export function sourceRequestOf(form: SourceForm, kind: SecretSourceKind): SecretSourceRequest {
  const settings: Record<string, unknown> = {};
  const secrets: Record<string, string> = {};
  for (const field of kind.fields) {
    if (!fieldVisible(field, form.values, kind)) {
      continue;
    }
    if (field.kind === 'switch') {
      settings[field.name] = form.flags[field.name] === true;
      continue;
    }
    const raw = form.values[field.name] ?? '';
    const text = raw.trim();
    if (text === '') {
      continue;
    }
    if (field.secret) {
      secrets[field.name] = field.kind === 'secret-text' ? raw : text;
    } else {
      settings[field.name] = text;
    }
  }
  return {
    name: form.name.trim(),
    kind: form.id === null ? form.kind : null,
    refreshMinutes: wholeNumber(form.refreshMinutes),
    maxStaleHours: wholeNumber(form.maxStaleHours),
    settings: settings as SecretSourceRequest['settings'],
    secrets
  };
}

export function sourceFormIssues(
  form: SourceForm,
  kind: SecretSourceKind,
  storedSecrets: readonly string[],
  options: Pick<SecretSourceOptions, 'minRefreshMinutes' | 'maxRefreshMinutes' | 'maxMaxStaleHours'>,
  t: Translate
): FieldIssue[] {
  const issues: FieldIssue[] = [];
  if (form.name.trim() === '') {
    issues.push({ field: 'name', text: t('secretSources.form.nameRequired') });
  }
  for (const field of kind.fields) {
    if (!field.required || field.kind === 'switch' || !fieldVisible(field, form.values, kind)) {
      continue;
    }
    const empty = (form.values[field.name] ?? '').trim() === '';
    if (empty && !(field.secret && storedSecrets.includes(field.name)) && !(field.default != null && !field.secret)) {
      issues.push({ field: sourceFieldKey(field), text: t('secretSources.form.required') });
    }
  }
  const refresh = wholeNumber(form.refreshMinutes);
  if (refresh === null || refresh < options.minRefreshMinutes || refresh > options.maxRefreshMinutes) {
    issues.push({ field: 'refreshMinutes', text: t('secretSources.form.refreshRange', { min: options.minRefreshMinutes, max: options.maxRefreshMinutes }) });
  }
  const stale = wholeNumber(form.maxStaleHours);
  if (stale === null || stale > options.maxMaxStaleHours) {
    issues.push({ field: 'maxStaleHours', text: t('secretSources.form.staleRange', { max: options.maxMaxStaleHours }) });
  }
  return issues;
}

export function sourceLocation(source: Pick<SecretSource, 'settings'>): string {
  const settings = source.settings as Record<string, unknown>;
  for (const name of locationSettings) {
    const value = settings[name];
    if (typeof value === 'string' && value.trim() !== '') {
      return value.trim();
    }
  }
  return '';
}

export function sourceSignIn(source: Pick<SecretSource, 'settings'>, kind: SecretSourceKind | undefined): string {
  const settings = source.settings as Record<string, unknown>;
  const value = settings['auth'];
  if (typeof value === 'string' && value !== '') {
    return value;
  }
  return kind?.fields.find((field) => field.name === 'auth')?.default ?? '';
}

export function choiceOf(reference: ExternalSecretReference | null | undefined): SecretChoice {
  return reference == null
    ? { mode: 'stored', sourceId: '', path: '', field: '' }
    : { mode: 'external', sourceId: reference.sourceId, path: reference.path, field: reference.field ?? '' };
}

export function sameChoice(left: SecretChoice, right: SecretChoice): boolean {
  return left.mode === right.mode && left.sourceId === right.sourceId && left.path.trim() === right.path.trim() && left.field.trim() === right.field.trim();
}

export function referenceRequest(choice: SecretChoice): ExternalSecretReferenceRequest | null {
  if (choice.mode !== 'external') {
    return null;
  }
  const field = choice.field.trim();
  return { sourceId: choice.sourceId, path: choice.path.trim(), field: field === '' ? null : field };
}

export function choiceIssues(choice: SecretChoice, sources: readonly SecretSource[], kinds: readonly SecretSourceKind[], prefix: string, t: Translate): FieldIssue[] {
  if (choice.mode !== 'external') {
    return [];
  }
  const issues: FieldIssue[] = [];
  const source = sources.find((candidate) => candidate.id === choice.sourceId);
  if (source === undefined) {
    issues.push({ field: `${prefix}.sourceId`, text: t('secretChoice.sourceRequired') });
    return issues;
  }
  if (choice.path.trim() === '') {
    issues.push({ field: `${prefix}.path`, text: t('secretChoice.pathRequired') });
  }
  if (choice.field.trim() === '' && kinds.find((kind) => kind.kind === source.kind)?.fieldRequired === true) {
    issues.push({ field: `${prefix}.field`, text: t('secretChoice.fieldRequired') });
  }
  return issues;
}

export function externalState(secret: Pick<ExternalSecret, 'available' | 'errorCode'>): ExternalState {
  if (!secret.available) {
    return 'unavailable';
  }
  return secret.errorCode == null ? 'available' : 'stale';
}

export function referenceText(reference: Pick<ExternalSecretReference, 'path' | 'field'>): string {
  return reference.field == null || reference.field === '' ? reference.path : `${reference.path} : ${reference.field}`;
}
