import { ApiError } from './api/client';
import type { PasswordCheck, SecondFactorEnrolment, SetupProgress } from './api/types';

export type StepState = 'done' | 'open' | 'not-started';

export interface StepView {
  number: number;
  key: string;
  state: StepState;
}

export interface FieldIssue {
  field: string;
  text: string;
}

export type Translate = (key: string, params?: Record<string, string | number>) => string;

export const stepKeys: readonly string[] = ['token', 'administrator', 'language-and-time', 'key', 'escrow', 'network', 'finish'];
export const minimumPasswordLength = 12;
export const minimumPassphraseLength = 12;
export const userNameLimit = 64;

function isStepState(value: string): value is StepState {
  return value === 'done' || value === 'open' || value === 'not-started';
}

export function wizardSteps(progress: SetupProgress | null, tokenAccepted: boolean): StepView[] {
  if (progress === null) {
    return stepKeys.map((key, index) => ({
      number: index + 1,
      key,
      state: index === 0 ? (tokenAccepted ? 'done' : 'open') : index === 1 && tokenAccepted ? 'open' : 'not-started'
    }));
  }
  return stepKeys.map((key, index) => {
    const state = progress.steps.find((step) => step.number === index + 1)?.state ?? 'not-started';
    return { number: index + 1, key, state: isStepState(state) ? state : 'not-started' };
  });
}

export function currentStep(steps: readonly StepView[]): number {
  return steps.find((step) => step.state === 'open')?.number ?? steps.length;
}

export function isReachable(steps: readonly StepView[], number: number): boolean {
  const step = steps.find((item) => item.number === number);
  return step !== undefined && (step.state === 'done' || number === currentStep(steps));
}

export function resolveStep(steps: readonly StepView[], requested: number | null): number {
  return requested !== null && isReachable(steps, requested) ? requested : currentStep(steps);
}

export function parseStepParameter(search: string): number | null {
  const value = new URLSearchParams(search).get('step');
  if (value === null || !/^[1-9][0-9]*$/.test(value)) {
    return null;
  }
  const number = Number(value);
  return number <= stepKeys.length ? number : null;
}

export function continueTarget(steps: readonly StepView[], number: number): number | null {
  if (number >= steps.length) {
    return null;
  }
  const done = steps.find((step) => step.number === number)?.state === 'done';
  return isReachable(steps, number + 1) || !done ? number + 1 : currentStep(steps);
}

export function backTarget(steps: readonly StepView[], number: number): number | null {
  for (let candidate = number - 1; candidate >= 1; candidate--) {
    if (isReachable(steps, candidate)) {
      return candidate;
    }
  }
  return null;
}

export function passwordLength(password: string): number {
  let normalized = password;
  try {
    normalized = password.normalize('NFKC');
  } catch {
    normalized = password;
  }
  return [...normalized].length;
}

export type LeakState = 'needs-token' | 'too-short' | 'checking' | 'clean' | 'leaked' | 'unknown';

export function leakState(password: string, check: PasswordCheck | null, checking: boolean, tokenAccepted: boolean): LeakState {
  if (passwordLength(password) < minimumPasswordLength) {
    return 'too-short';
  }
  if (!tokenAccepted) {
    return 'needs-token';
  }
  if (checking || check === null) {
    return checking ? 'checking' : 'unknown';
  }
  return check.compromised ? 'leaked' : 'clean';
}

export function passwordText(password: string, state: LeakState, t: Translate, plural: (key: string, count: number) => string): string {
  const length = plural('wizard.admin.length', passwordLength(password));
  const minimum = t('wizard.admin.minimum', { count: minimumPasswordLength });
  switch (state) {
    case 'clean':
      return `${length} ${minimum} ${t('wizard.admin.notLeaked')}`;
    case 'leaked':
      return `${length} ${minimum} ${t('wizard.admin.leaked')}`;
    case 'checking':
      return `${length} ${minimum} ${t('wizard.admin.checking')}`;
    case 'needs-token':
      return `${length} ${minimum} ${t('wizard.admin.needsToken')}`;
    default:
      return `${length} ${minimum}`;
  }
}

const userNameCharacters = /^[\p{L}\p{N}._@-]+$/u;

export interface AdministratorForm {
  userName: string;
  displayName: string;
  password: string;
  passwordAgain: string;
}

export function validateAdministrator(form: AdministratorForm, tokenAccepted: boolean, leaked: boolean, t: Translate): FieldIssue[] {
  const issues: FieldIssue[] = [];
  if (!tokenAccepted) {
    issues.push({ field: 'token', text: t('wizard.token.required') });
  }
  if (form.userName.trim() === '') {
    issues.push({ field: 'userName', text: t('wizard.admin.userNameRequired') });
  } else if (form.userName !== form.userName.trim() || form.userName.length > userNameLimit || !userNameCharacters.test(form.userName)) {
    issues.push({ field: 'userName', text: t('wizard.admin.userNameInvalid') });
  }
  if (passwordLength(form.password) < minimumPasswordLength) {
    issues.push({ field: 'password', text: t('wizard.admin.passwordTooShort', { count: minimumPasswordLength }) });
  } else if (leaked) {
    issues.push({ field: 'password', text: t('wizard.admin.leaked') });
  }
  if (form.password !== form.passwordAgain) {
    issues.push({ field: 'passwordAgain', text: t('wizard.admin.mismatch') });
  }
  return issues;
}

export function validatePassphrase(passphrase: string, again: string, t: Translate): FieldIssue[] {
  const issues: FieldIssue[] = [];
  if (passwordLength(passphrase) < minimumPassphraseLength) {
    issues.push({ field: 'passphrase', text: t('wizard.escrow.passphraseTooShort', { count: minimumPassphraseLength }) });
  }
  if (passphrase !== again) {
    issues.push({ field: 'passphraseAgain', text: t('wizard.escrow.mismatch') });
  }
  return issues;
}

export function issuesFromError(error: unknown, fieldMap: Record<string, string> = {}): FieldIssue[] {
  if (!(error instanceof ApiError)) {
    return [];
  }
  return error.fieldErrors.map((item) => ({ field: fieldMap[item.field] ?? item.field, text: item.message }));
}

export function firstIssueField(issues: readonly FieldIssue[], order: readonly string[]): string | null {
  for (const field of order) {
    if (issues.some((issue) => issue.field === field)) {
      return field;
    }
  }
  return issues[0]?.field ?? null;
}

export function issueFor(issues: readonly FieldIssue[], field: string): string | null {
  return issues.find((issue) => issue.field === field)?.text ?? null;
}

export function otpauthUri(enrolment: SecondFactorEnrolment): string {
  const label = encodeURIComponent(`${enrolment.issuer}:${enrolment.accountName}`);
  const query = new URLSearchParams({
    secret: enrolment.secret,
    issuer: enrolment.issuer,
    algorithm: enrolment.algorithm,
    digits: String(enrolment.digits),
    period: String(enrolment.periodSeconds)
  });
  return ['otpauth:', '', `totp/${label}?${query.toString()}`].join('/');
}

export function groupText(text: string, size = 4): string {
  const groups: string[] = [];
  for (let i = 0; i < text.length; i += size) {
    groups.push(text.slice(i, i + size));
  }
  return groups.join(' ');
}

export function crc16(text: string): number {
  let crc = 0xffff;
  for (const byte of new TextEncoder().encode(text)) {
    crc ^= byte << 8;
    for (let bit = 0; bit < 8; bit++) {
      crc = (crc & 0x8000) !== 0 ? ((crc << 1) ^ 0x1021) & 0xffff : (crc << 1) & 0xffff;
    }
  }
  return crc;
}

export interface SheetRow {
  number: number;
  groups: string[];
  checksum: string;
}

export function compactDocument(document: string): string {
  try {
    return JSON.stringify(JSON.parse(document));
  } catch {
    return document.replace(/\s+/g, '');
  }
}

export function sheetRows(document: string, width = 48, group = 4): SheetRow[] {
  const rows: SheetRow[] = [];
  for (let offset = 0, number = 1; offset < document.length; offset += width, number++) {
    const text = document.slice(offset, offset + width);
    const groups: string[] = [];
    for (let i = 0; i < text.length; i += group) {
      groups.push(text.slice(i, i + group));
    }
    rows.push({ number, groups, checksum: crc16(text).toString(16).toUpperCase().padStart(4, '0') });
  }
  return rows;
}

export function offsetLabel(minutes: number): string {
  const sign = minutes < 0 ? '-' : '+';
  const absolute = Math.abs(minutes);
  const hours = String(Math.floor(absolute / 60)).padStart(2, '0');
  const rest = String(absolute % 60).padStart(2, '0');
  return `UTC${sign}${hours}:${rest}`;
}

export function openStepsSummary(open: readonly number[], t: Translate): string {
  if (open.length === 0) {
    return t('wizard.finish.ready');
  }
  if (open.length === 1) {
    return t('wizard.finish.openOne', { step: open[0] ?? 0 });
  }
  const list = open.slice(0, -1).join(', ');
  return t('wizard.finish.openMany', { steps: list, last: open[open.length - 1] ?? 0 });
}

export function downloadName(prefix: string, extension: string, now: Date = new Date()): string {
  const stamp = now.toISOString().slice(0, 19).replace(/[-:]/g, '').replace('T', '-');
  return `${prefix}-${stamp}.${extension}`;
}
