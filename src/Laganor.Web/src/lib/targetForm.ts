import type { DayOfWeek, ExternalSecretReferenceRequest, StorageField, StorageKind, TargetDraft, TargetDraftRequest } from './api/types';
import { choiceOf, referenceRequest, type SecretChoice } from './secretSources';
import type { FieldIssue } from './setup';
import { deriveIdentifier } from './sourceForm';

export type RetryChoice = 'retry-5' | 'retry-3' | 'none';
export type FieldValue = string | boolean;

export const fallbackTargetIdentifier = 'target';
export const bytesPerMegabyte = 1_000_000;
export const weekdays: readonly DayOfWeek[] = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
export const workingDays: readonly DayOfWeek[] = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'];

export const retryPolicies: Record<RetryChoice, { maxAttempts: number; initialDelaySeconds: number; maxDelaySeconds: number }> = {
  'retry-5': { maxAttempts: 6, initialDelaySeconds: 2, maxDelaySeconds: 60 },
  'retry-3': { maxAttempts: 4, initialDelaySeconds: 2, maxDelaySeconds: 60 },
  none: { maxAttempts: 1, initialDelaySeconds: 2, maxDelaySeconds: 60 }
};

export interface TargetForm {
  kind: string;
  name: string;
  identifier: string;
  identifierEdited: boolean;
  values: Record<string, FieldValue>;
  secrets: Record<string, string>;
  choices: Record<string, SecretChoice>;
  lockOn: boolean;
  lockMode: string;
  lockDays: string;
  limitOn: boolean;
  limitMegabytes: string;
  days: DayOfWeek[];
  from: string;
  to: string;
  parallel: string;
  retry: RetryChoice;
  storageClass: string;
  keepDaily: string;
  keepWeekly: string;
  keepMonthly: string;
  keepYearly: string;
}

export function emptyTargetForm(kind: StorageKind | null): TargetForm {
  const form: TargetForm = {
    kind: '',
    name: '',
    identifier: '',
    identifierEdited: false,
    values: {},
    secrets: {},
    choices: {},
    lockOn: false,
    lockMode: '',
    lockDays: '30',
    limitOn: false,
    limitMegabytes: '40',
    days: [...workingDays],
    from: '08:00',
    to: '18:00',
    parallel: '',
    retry: 'retry-5',
    storageClass: '',
    keepDaily: '7',
    keepWeekly: '5',
    keepMonthly: '12',
    keepYearly: '0'
  };
  return kind === null ? form : withKind(form, kind);
}

export function withKind(form: TargetForm, kind: StorageKind): TargetForm {
  const description = kind.description;
  const values: Record<string, FieldValue> = {};
  for (const field of description.fields) {
    if (field.secret) {
      continue;
    }
    if (field.kind === 'switch') {
      values[field.name] = field.default === 'true';
    } else {
      values[field.name] = field.kind === 'choice' ? (field.default ?? field.choices[0]?.value ?? '') : (field.default ?? '');
    }
  }
  const protection = description.protection;
  const transfer = description.transfer;
  return {
    ...form,
    kind: kind.kind,
    values,
    secrets: {},
    lockOn: false,
    lockMode: protection.modes[0]?.value ?? '',
    lockDays: String(protection.suggestedDays[0] ?? 30),
    parallel: transfer.defaultParallelUploads == null ? '' : String(transfer.defaultParallelUploads),
    storageClass: transfer.storageClasses[0]?.value ?? ''
  };
}

export function deriveTargetIdentifier(name: string, existing: readonly string[]): string {
  const id = deriveIdentifier(name.trim() === '' ? fallbackTargetIdentifier : name, existing);
  return id === 'server' && name.trim() !== 'server' ? deriveIdentifier(fallbackTargetIdentifier, existing) : id;
}

export function isVisible(field: Pick<StorageField, 'visibleWhen'>, values: Record<string, FieldValue>): boolean {
  if (field.visibleWhen == null) {
    return true;
  }
  const cut = field.visibleWhen.indexOf('=');
  if (cut <= 0) {
    return true;
  }
  const current = values[field.visibleWhen.slice(0, cut)];
  return field.visibleWhen
    .slice(cut + 1)
    .split('|')
    .includes(typeof current === 'string' ? current : String(current ?? ''));
}

export function wholeNumber(value: string): number | null {
  const trimmed = value.trim();
  return /^\d+$/.test(trimmed) ? Number(trimmed) : null;
}

export function megabytes(value: string): number | null {
  const trimmed = value.trim().replace(',', '.');
  if (!/^\d+(\.\d+)?$/.test(trimmed)) {
    return null;
  }
  const parsed = Number(trimmed);
  return parsed > 0 ? parsed : null;
}

export function toTargetRequest(form: TargetForm, kind: StorageKind | null): TargetDraftRequest {
  const settings: Record<string, unknown> = {};
  const secrets: Record<string, string> = {};
  const references: Record<string, ExternalSecretReferenceRequest> = {};
  if (kind !== null) {
    for (const field of kind.description.fields) {
      if (!isVisible(field, form.values)) {
        continue;
      }
      if (field.secret) {
        const choice = form.choices[field.name];
        const reference = choice === undefined ? null : referenceRequest(choice);
        if (reference !== null) {
          references[field.name] = reference;
          continue;
        }
        const typed = form.secrets[field.name] ?? '';
        if (typed !== '') {
          secrets[field.name] = typed;
        }
        continue;
      }
      const value = form.values[field.name];
      if (field.kind === 'switch') {
        settings[field.name] = value === true;
      } else if (typeof value === 'string' && value.trim() !== '') {
        settings[field.name] = field.kind === 'number' && wholeNumber(value) !== null ? Number(value.trim()) : value.trim();
      }
    }
    const protection = kind.description.protection;
    if (form.lockOn && protection.modeSetting != null && protection.daysSetting != null) {
      settings[protection.modeSetting] = form.lockMode;
      const days = wholeNumber(form.lockDays);
      settings[protection.daysSetting] = days ?? form.lockDays;
    }
    const transfer = kind.description.transfer;
    if (transfer.parallelUploadsSetting != null && wholeNumber(form.parallel) !== null) {
      settings[transfer.parallelUploadsSetting] = Number(form.parallel);
    }
    if (transfer.storageClassSetting != null && form.storageClass !== '') {
      settings[transfer.storageClassSetting] = form.storageClass;
    }
  }
  const limit = megabytes(form.limitMegabytes);
  const request: TargetDraftRequest = {
    kind: form.kind,
    name: form.name.trim(),
    id: form.identifierEdited ? form.identifier.trim() : null,
    settings: settings as TargetDraftRequest['settings'],
    retention: {
      keepDaily: wholeNumber(form.keepDaily) ?? 0,
      keepWeekly: wholeNumber(form.keepWeekly) ?? 0,
      keepMonthly: wholeNumber(form.keepMonthly) ?? 0,
      keepYearly: wholeNumber(form.keepYearly) ?? 0
    },
    bandwidthLimitBytesPerSecond: form.limitOn ? (limit === null ? 0 : Math.round(limit * bytesPerMegabyte)) : null,
    bandwidthWindow: form.limitOn ? { days: [...form.days], from: form.from.trim(), to: form.to.trim() } : null,
    retry: { ...retryPolicies[form.retry] }
  };
  if (Object.keys(secrets).length > 0) {
    request.secrets = secrets;
  }
  if (Object.keys(references).length > 0) {
    request.secretReferences = references;
  }
  return request;
}

export function targetChoiceIssues(form: TargetForm, kind: StorageKind | null, draft: Pick<TargetDraft, 'secrets'> | null, t: (key: string) => string): FieldIssue[] {
  const issues: FieldIssue[] = [];
  if (kind === null) {
    return issues;
  }
  for (const field of kind.description.fields) {
    if (!field.secret || !isVisible(field, form.values)) {
      continue;
    }
    const choice = form.choices[field.name] ?? choiceOf(null);
    const prefix = `secretReferences.${field.name}`;
    if (choice.mode === 'stored') {
      const current = draft?.secrets.find((secret) => secret.name === field.name)?.reference;
      if (current != null && (form.secrets[field.name] ?? '') === '') {
        issues.push({ field: prefix, text: t('secretChoice.enterValue') });
      }
    } else if (choice.sourceId === '') {
      issues.push({ field: `${prefix}.sourceId`, text: t('secretChoice.sourceRequired') });
    } else if (choice.path.trim() === '') {
      issues.push({ field: `${prefix}.path`, text: t('secretChoice.pathRequired') });
    }
  }
  return issues;
}

function settingText(value: unknown): string | null {
  if (typeof value === 'string') {
    return value;
  }
  return typeof value === 'number' || typeof value === 'boolean' ? String(value) : null;
}

export function retryChoiceOf(maxAttempts: number): RetryChoice {
  const match = (Object.keys(retryPolicies) as RetryChoice[]).find((choice) => retryPolicies[choice].maxAttempts === maxAttempts);
  return match ?? 'retry-5';
}

export function targetFormFromDraft(draft: TargetDraft, kind: StorageKind | null): TargetForm {
  const base = emptyTargetForm(kind);
  const settings = draft.settings as Record<string, unknown>;
  const values: Record<string, FieldValue> = { ...base.values };
  if (kind !== null) {
    for (const field of kind.description.fields) {
      if (field.secret) {
        continue;
      }
      const stored = settings[field.name];
      if (field.kind === 'switch') {
        values[field.name] = stored === true || stored === 'true';
      } else if (settingText(stored) !== null) {
        values[field.name] = settingText(stored) ?? '';
      } else if (field.kind !== 'choice') {
        values[field.name] = '';
      }
    }
  }
  const protection = kind?.description.protection;
  const transfer = kind?.description.transfer;
  const lockMode = protection?.modeSetting == null ? null : settingText(settings[protection.modeSetting]);
  const lockDays = protection?.daysSetting == null ? null : settingText(settings[protection.daysSetting]);
  const parallel = transfer?.parallelUploadsSetting == null ? null : settingText(settings[transfer.parallelUploadsSetting]);
  const storageClass = transfer?.storageClassSetting == null ? null : settingText(settings[transfer.storageClassSetting]);
  const limit = draft.bandwidthLimitBytesPerSecond;
  const window = draft.bandwidthWindow;
  const retention = draft.retention;
  return {
    ...base,
    kind: draft.kind,
    name: draft.name,
    identifier: draft.effectiveId,
    identifierEdited: true,
    values,
    secrets: {},
    choices: Object.fromEntries(draft.secrets.map((secret) => [secret.name, choiceOf(secret.reference)])),
    lockOn: lockMode !== null && lockMode !== '',
    lockMode: lockMode !== null && lockMode !== '' ? lockMode : base.lockMode,
    lockDays: lockDays ?? base.lockDays,
    limitOn: limit != null,
    limitMegabytes: limit == null ? base.limitMegabytes : String(limit / bytesPerMegabyte),
    days: window == null ? base.days : [...window.days],
    from: window == null ? base.from : window.from.slice(0, 5),
    to: window == null ? base.to : window.to.slice(0, 5),
    parallel: parallel ?? base.parallel,
    retry: retryChoiceOf(draft.retry.maxAttempts),
    storageClass: storageClass ?? base.storageClass,
    keepDaily: String(retention?.keepDaily ?? 0),
    keepWeekly: String(retention?.keepWeekly ?? 0),
    keepMonthly: String(retention?.keepMonthly ?? 0),
    keepYearly: String(retention?.keepYearly ?? 0)
  };
}

export function snapshotTarget(request: TargetDraftRequest): string {
  const { secrets, ...rest } = request;
  return JSON.stringify(rest) + (secrets === undefined || secrets === null ? '' : '\u0000secrets');
}

export function connectionFieldsKey(form: TargetForm): string {
  return JSON.stringify([form.kind, form.values, form.choices]);
}

export function connectionKey(form: TargetForm): string {
  return JSON.stringify([form.kind, form.values, form.lockOn, form.lockMode]);
}

export function isTargetDirty(form: TargetForm, initial: TargetForm, kind: StorageKind | null = null): boolean {
  if (form.name.trim() !== '' || form.identifierEdited || Object.values(form.secrets).some((value) => value !== '')) {
    return true;
  }
  const typed = (value: TargetForm): string =>
    JSON.stringify([value.limitOn, value.limitMegabytes, value.days, value.from, value.to, value.retry, value.keepDaily, value.keepWeekly, value.keepMonthly, value.keepYearly, value.lockOn]);
  if (typed(form) !== typed(initial)) {
    return true;
  }
  const defaults = kind === null ? (form.kind === initial.kind ? initial : null) : withKind(initial, kind);
  if (defaults === null) {
    return false;
  }
  const chosen = (value: TargetForm): string => JSON.stringify([value.values, value.lockMode, value.lockDays, value.parallel, value.storageClass]);
  return chosen(form) !== chosen(defaults);
}

export function retentionWaitsForLock(form: TargetForm): boolean {
  const lock = wholeNumber(form.lockDays);
  const daily = wholeNumber(form.keepDaily) ?? 0;
  return form.lockOn && lock !== null && daily < lock;
}

export function daysInRange(days: readonly DayOfWeek[]): { first: DayOfWeek; last: DayOfWeek } | null {
  const sorted = weekdays.filter((day) => days.includes(day));
  if (sorted.length < 2) {
    return null;
  }
  const first = weekdays.indexOf(sorted[0]!);
  const contiguous = sorted.every((day, index) => weekdays.indexOf(day) === first + index);
  return contiguous ? { first: sorted[0]!, last: sorted[sorted.length - 1]! } : null;
}

export function validTime(value: string): boolean {
  return /^([01]?\d|2[0-3]):[0-5]\d$/.test(value.trim());
}
