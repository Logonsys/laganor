import type {
  BackupKind,
  Operation,
  RestoreCheck,
  RestoreCondition,
  RestoreEvaluation,
  RestoreMode,
  RestorePlacement,
  RestorePlanStep,
  RestorePointKind,
  RestoreRequest,
  RestoreTimeline
} from './api/types';
import { formatBytes, formatUtc, utcDate, utcTime } from './format';

export type Translate = (key: string, params?: Record<string, string | number>) => string;

export interface RestoreKit {
  t: Translate;
  plural: (key: string, count: number, params?: Record<string, string | number>) => string;
  number: (value: number) => string;
  language: string;
}

export interface RestoreForm {
  database: string;
  point: RestorePointKind;
  time: string;
  backup: string;
  readFrom: string;
  targetSourceId: string;
  mode: RestoreMode;
  newName: string;
  nameEdited: boolean;
  placement: RestorePlacement;
  dataFolder: string;
  logFolder: string;
  check: boolean;
  leaveRestoring: boolean;
  drill: boolean;
  notify: boolean;
}

export const timePattern = /^(\d{4})-(\d{2})-(\d{2})[ T](\d{2}):(\d{2})(?::(\d{2}))?Z?$/;

export function parseUtcInput(text: string): Date | null {
  const match = timePattern.exec(text.trim());
  if (match === null) {
    return null;
  }
  const [year, month, day, hour, minute, second] = match.slice(1).map((part) => (part === undefined ? 0 : Number(part))) as [number, number, number, number, number, number];
  const date = new Date(Date.UTC(year, month - 1, day, hour, minute, second));
  const valid =
    date.getUTCFullYear() === year &&
    date.getUTCMonth() === month - 1 &&
    date.getUTCDate() === day &&
    date.getUTCHours() === hour &&
    date.getUTCMinutes() === minute &&
    date.getUTCSeconds() === second;
  return valid ? date : null;
}

export function formatUtcInput(value: string | Date | null | undefined): string {
  if (value === null || value === undefined || value === '') {
    return '';
  }
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? '' : `${utcDate(date)} ${utcTime(date)}`;
}

export type TimeProblem = 'invalid' | 'before' | 'after';

export function timeProblem(text: string, earliest: string | null | undefined, latest: string | null | undefined): TimeProblem | null {
  const date = parseUtcInput(text);
  if (date === null) {
    return 'invalid';
  }
  if (earliest != null && date.getTime() < new Date(earliest).getTime()) {
    return 'before';
  }
  if (latest != null && date.getTime() > new Date(latest).getTime()) {
    return 'after';
  }
  return null;
}

export function defaultName(database: string, now: Date): string {
  const stamp = `${String(now.getUTCMonth() + 1).padStart(2, '0')}${String(now.getUTCDate()).padStart(2, '0')}`;
  const suffix = `_restore_${stamp}`;
  const stem = database.replace(/[^A-Za-z0-9_\-.$#@]/g, '_').slice(0, Math.max(1, 63 - suffix.length));
  return stem + suffix;
}

export function requestOf(form: RestoreForm): RestoreRequest {
  const time = form.point === 'time' ? parseUtcInput(form.time) : null;
  return {
    database: form.database,
    point: {
      kind: form.point,
      utc: time === null ? null : time.toISOString(),
      artifactId: form.point === 'backup' && form.backup !== '' ? form.backup : null
    },
    readFrom: form.readFrom === '' ? null : form.readFrom,
    targetSourceId: form.targetSourceId === '' ? null : form.targetSourceId,
    mode: form.mode,
    newName: form.mode === 'new-database' ? form.newName.trim() : null,
    placement: form.placement,
    dataFolder: form.placement === 'chosen' ? form.dataFolder.trim() : null,
    logFolder: form.placement === 'chosen' && form.logFolder.trim() !== '' ? form.logFolder.trim() : null,
    check: form.check,
    leaveRestoring: form.leaveRestoring,
    drill: form.drill,
    confirmation: null,
    acknowledged: null
  };
}

export function requestKey(form: RestoreForm): string {
  return JSON.stringify(requestOf(form));
}

export interface PlanRow {
  first: number;
  last: number;
  kind: BackupKind;
  count: number;
  takenFrom: string;
  takenTo: string | null;
  size: number | null;
  download: number;
  targetName: string;
  keys: string[];
  encrypted: boolean;
  integrity: RestorePlanStep['integrity'];
}

export function planRows(steps: readonly RestorePlanStep[]): PlanRow[] {
  const rows: PlanRow[] = [];
  for (const step of steps) {
    const last = rows.at(-1);
    if (step.kind === 'log' && last !== undefined && last.kind === 'log' && last.targetName === step.targetName && last.integrity.kind === step.integrity.kind) {
      last.count += 1;
      last.takenTo = step.startedUtc;
      last.download += step.downloadBytes;
      last.last = step.step;
      if (step.keyId != null && !last.keys.includes(step.keyId)) {
        last.keys.push(step.keyId);
      }
      continue;
    }
    rows.push({
      first: step.step,
      last: step.step,
      kind: step.kind,
      count: 1,
      takenFrom: step.kind === 'log' ? step.startedUtc : step.finishedUtc,
      takenTo: null,
      size: step.kind === 'log' ? null : step.plaintextSize,
      download: step.downloadBytes,
      targetName: step.targetName,
      keys: step.keyId == null ? [] : [step.keyId],
      encrypted: step.encrypted,
      integrity: step.integrity
    });
  }
  return rows;
}

export interface LaneMark {
  left: number;
  width: number;
  state: string;
  at: string;
}

export interface Lanes {
  full: LaneMark[];
  differential: LaneMark[];
  log: LaneMark[];
  selected: LaneMark | null;
  axis: string[];
}

const dayMs = 86_400_000;

function position(time: string | Date, from: number, span: number): number {
  const value = (time instanceof Date ? time : new Date(time)).getTime();
  return Math.min(100, Math.max(0, ((value - from) / span) * 100));
}

export function lanes(timeline: RestoreTimeline, point: Date | null): Lanes {
  const from = new Date(timeline.fromUtc).getTime();
  const to = new Date(timeline.toUtc).getTime();
  const span = Math.max(1, to - from);
  const tick = (time: string, state: string): LaneMark => ({ left: position(time, from, span), width: 0, state, at: time });
  const full = timeline.items.filter((item) => item.kind === 'full').map((item) => tick(item.finishedUtc, item.state));
  const differential = timeline.items.filter((item) => item.kind === 'differential').map((item) => tick(item.finishedUtc, item.state));
  const log: LaneMark[] = [];
  let previous: string | null = null;
  let afterLog = false;
  for (const item of timeline.items.filter((entry) => entry.kind !== 'differential').sort((a, b) => a.startedUtc.localeCompare(b.startedUtc))) {
    if (item.kind === 'full') {
      if (item.state === 'stored' && !afterLog) {
        previous = item.finishedUtc;
      }
      continue;
    }
    if (item.state !== 'stored') {
      log.push(tick(item.startedUtc, item.state));
      continue;
    }
    const end = position(item.startedUtc, from, span);
    const current = log.at(-1);
    if (item.continues && previous !== null) {
      const start = position(previous, from, span);
      if (current !== undefined && current.state === 'stored' && Math.abs(current.left + current.width - start) < 0.05) {
        current.width = end - current.left;
      } else {
        log.push({ left: start, width: end - start, state: 'stored', at: item.startedUtc });
      }
    } else {
      log.push({ left: end, width: 0, state: 'stored', at: item.startedUtc });
    }
    previous = item.startedUtc;
    afterLog = true;
  }
  const axis: string[] = [];
  for (let day = Math.floor(from / dayMs) * dayMs + dayMs; day <= to; day += dayMs) {
    axis.push(utcDate(new Date(day)).slice(5));
  }
  return { full, differential, log, selected: point === null ? null : { left: position(point, from, span), width: 0, state: 'selected', at: point.toISOString() }, axis };
}

export function laneKinds(methods: readonly { kind: BackupKind; unit: string }[] | null): BackupKind[] {
  const kinds: BackupKind[] = ['full', 'differential', 'log'];
  return methods === null ? kinds : kinds.filter((kind) => methods.some((method) => method.kind === kind && (method.unit === 'database' || method.unit === 'instance')));
}

export function laneDescription(kind: BackupKind, timeline: RestoreTimeline, kit: RestoreKit): string {
  const items = timeline.items.filter((item) => item.kind === kind);
  const failed = items.filter((item) => item.state !== 'stored');
  if (items.length === 0) {
    return kit.t(`restore.lane.none.${kind}`);
  }
  const base = kit.plural(`restore.lane.count.${kind}`, items.length - failed.length);
  if (failed.length === 0) {
    return base;
  }
  const dates = failed.map((item) => formatUtc(item.startedUtc)).join(', ');
  return `${base}; ${kit.plural('restore.lane.failed', failed.length, { dates })}`;
}

export function blockingChecks(evaluation: RestoreEvaluation | null): RestoreCheck[] {
  return evaluation?.checks.filter((check) => check.status === 'failure') ?? [];
}

export function pendingAcknowledgements(evaluation: RestoreEvaluation | null, acknowledged: readonly string[]): string[] {
  return (evaluation?.acknowledgementsNeeded ?? []).filter((code) => !acknowledged.includes(code));
}

export type StartBlocker = 'loading' | 'fields' | 'problem' | 'blocked' | 'acknowledge' | 'confirm' | 'busy';

export function startBlocker(
  evaluation: RestoreEvaluation | null,
  current: boolean,
  acknowledged: readonly string[],
  confirmation: string,
  busy: boolean
): StartBlocker | null {
  if (busy) {
    return 'busy';
  }
  if (evaluation === null || !current) {
    return 'loading';
  }
  if (evaluation.fieldErrors.length > 0) {
    return 'fields';
  }
  if (evaluation.plan == null) {
    return 'problem';
  }
  if (blockingChecks(evaluation).length > 0) {
    return 'blocked';
  }
  if (pendingAcknowledgements(evaluation, acknowledged).length > 0) {
    return 'acknowledge';
  }
  if (evaluation.confirmationNeeded != null && confirmation !== evaluation.confirmationNeeded) {
    return 'confirm';
  }
  return null;
}

export function formatSeconds(seconds: number, kit: RestoreKit): string {
  const total = Math.max(0, Math.round(seconds));
  if (total < 60) {
    return kit.t('restore.duration.seconds', { count: kit.number(Math.max(1, total)) });
  }
  const minutes = Math.round(total / 60);
  if (minutes < 60) {
    return kit.t('restore.duration.minutes', { count: kit.number(minutes) });
  }
  return kit.t('restore.duration.hours', { hours: kit.number(Math.floor(minutes / 60)), minutes: kit.number(minutes % 60) });
}

export interface RichLine {
  template: string;
  mono: Record<string, string>;
  plain: Record<string, string>;
}

function bytes(value: number | null | undefined, kit: RestoreKit): string {
  return value == null ? '' : formatBytes(value, kit.language);
}

function filesText(count: number, kit: RestoreKit): string {
  return kit.plural('restore.files', count);
}

export function checkLine(check: RestoreCheck, kit: RestoreKit): RichLine {
  const t = kit.t;
  const key = `restore.check.${check.code}.${check.variant}`;
  const mono: Record<string, string> = {};
  const plain: Record<string, string> = {};
  if (check.database != null) mono.database = check.database;
  if (check.server != null) plain.server = check.server;
  if (check.login != null) mono.login = check.login;
  if (check.path != null) mono.path = check.path;
  if (check.pointUtc != null) mono.time = formatUtc(check.pointUtc);
  if (check.neededBytes != null) plain.needed = bytes(check.neededBytes, kit);
  if (check.freeBytes != null) plain.free = bytes(check.freeBytes, kit);
  if (check.reason != null) plain.reason = check.reason.message;
  switch (check.code) {
    case 'download': {
      const downloads = check.downloads ?? [];
      const parts = downloads.map((download) => t('restore.check.download.part', { size: bytes(download.bytes, kit), target: download.targetName, files: filesText(download.files, kit) }));
      plain.parts = parts.length > 0 ? parts.join(', ') : t('restore.check.download.nothing');
      return { template: t(key), mono, plain };
    }
    case 'key': {
      const keys = check.keys ?? [];
      mono.keys = keys.filter((entry) => (check.variant === 'missing' ? !entry.available : true)).map((entry) => entry.keyId).join(', ');
      return { template: t(key), mono, plain };
    }
    case 'sessions':
      return { template: kit.plural('restore.check.sessions.replace', check.sessions ?? 0, { database: '{database}' }), mono, plain };
    case 'duration': {
      if (check.basis != null) {
        plain.basis = t(check.basis.drill ? 'restore.check.duration.basisDrill' : 'restore.check.duration.basisRestore', { database: check.basis.database, date: formatUtc(check.basis.finishedUtc) });
      }
      if (check.seconds != null) plain.total = formatSeconds(check.seconds, kit);
      if (check.downloadSeconds != null) plain.download = formatSeconds(check.downloadSeconds, kit);
      if (check.restoreSeconds != null) plain.restore = formatSeconds(check.restoreSeconds, kit);
      if (check.checkSeconds != null) plain.check = formatSeconds(check.checkSeconds, kit);
      const withCheck = check.checkSeconds != null && check.checkSeconds > 0;
      const variant = check.variant === 'estimate' && withCheck ? 'estimateCheck' : check.variant;
      return { template: t(`restore.check.duration.${variant}`), mono, plain };
    }
    default:
      return { template: t(key), mono, plain };
  }
}

export function checkTone(check: RestoreCheck): 'bad' | 'warn' | null {
  return check.status === 'failure' ? 'bad' : check.status === 'warning' ? 'warn' : null;
}

export interface RestoreRunResult {
  restoreId: number;
  outcome: string;
  condition: RestoreCondition;
  database: string;
  targetSourceId: string;
  targetDatabase: string;
  pointUtc: string | null;
  drill: boolean;
  checkOutcome: string | null;
  checkErrors: number | null;
  failedPhase: string | null;
  failedStep: number | null;
  errorCode: string | null;
  stagingRemoved: boolean;
  serverRead?: boolean;
}

export function readRunResult(operation: Pick<Operation, 'result'> | null | undefined): RestoreRunResult | null {
  const result = operation?.result as unknown;
  if (typeof result !== 'object' || result === null) {
    return null;
  }
  const value = result as Record<string, unknown>;
  return typeof value.restoreId === 'number' && typeof value.outcome === 'string' ? (result as RestoreRunResult) : null;
}

export function conditionKey(condition: RestoreCondition | null | undefined): string {
  return `restore.condition.${condition ?? 'existing-unknown'}`;
}

export function outcomeTone(outcome: string): 'bad' | 'warn' | 'none' | 'calm' | 'run' {
  switch (outcome) {
    case 'failed':
      return 'bad';
    case 'completed-with-errors':
      return 'warn';
    case 'cancelled':
      return 'none';
    case 'running':
      return 'run';
    default:
      return 'calm';
  }
}
