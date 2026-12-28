import type {
  BackupKind,
  BackupUnit,
  BackupWindow,
  DayOfWeek,
  Give,
  Job,
  JobKindOption,
  JobMissedStart,
  JobRequest,
  JobScheduleRequest,
  JobScopeMode,
  JobUnit,
  Objective,
  PlanEvaluationRequest,
  RetentionPolicy,
  ScheduleRepeat,
  TargetKeep,
  TimeRange,
  WeekLane,
  WeekPlan
} from './api/types';
import { resolveNames } from './databaseNames';
import { retentionFieldsOf, retentionProblem, retentionRequestOf, type RetentionFields, type RetentionRequest } from './retention';
import { validTime, weekdays, wholeNumber } from './targetForm';
import type { Tone } from './tone';

export type Translate = (key: string, params?: Record<string, string | number>) => string;

export interface TextKit {
  t: Translate;
  plural: (key: string, count: number, params?: Record<string, string | number>) => string;
  language: string;
}

export type JobKind = 'full' | 'differential' | 'log';

export type JobCover = 'database' | 'instance';

export function asJobCover(unit: BackupUnit | undefined): JobCover {
  return unit === 'instance' ? 'instance' : 'database';
}

export function coversFor(options: readonly JobKindOption[], kind: JobKind): JobCover[] {
  const units = options.find((option) => option.kind === kind)?.units ?? [];
  const covers = units.filter((unit): unit is JobCover => unit === 'database' || unit === 'instance');
  return covers.length === 0 ? ['database'] : covers;
}
export const jobKinds: readonly JobKind[] = ['full', 'differential', 'log'];
export const repeats: readonly ScheduleRepeat[] = ['on-days', 'every-hours', 'every-minutes', 'cron'];
export const maxIntervalHours = 23;
export const maxIntervalMinutes = 720;
export const maxNameLength = 128;
export const maxObjectiveMinutes = 525_600;

export type RetentionForm = RetentionFields;

export interface TargetEntry {
  targetId: string;
  enabled: boolean;
  retention: RetentionForm | null;
}

export interface JobForm {
  name: string;
  kind: JobKind;
  cover: JobCover;
  enabled: boolean;
  repeat: ScheduleRepeat;
  days: DayOfWeek[];
  at: string;
  interval: string;
  cron: string;
  scope: JobScopeMode;
  databases: string[];
  parallelism: number;
  onlyInWindow: boolean;
  verifyAfterBackup: boolean;
  fullWhenChainBroken: boolean;
  runMissedStart: boolean;
  copyOnly: boolean | null;
  retryAttempts: number;
  retryDelay: number;
  alertAfter: number | null;
  stopAfter: number | null;
  targets: TargetEntry[] | null;
}

export interface WindowForm {
  days: DayOfWeek[];
  from: string;
  to: string;
}

export interface ObjectiveForm {
  loss: string;
  downtime: string;
}

export interface JobDraft {
  key: string;
  base: Job | null;
  live: Job | null;
  form: JobForm;
  scheduleTouched: boolean;
}

export interface FieldIssue {
  field: string;
  key: string;
  params?: Record<string, string | number>;
}

export function asJobKind(kind: BackupKind): JobKind {
  return kind === 'differential' || kind === 'log' ? kind : 'full';
}

const pad = (value: number): string => String(value).padStart(2, '0');

const cronDays: Record<string, DayOfWeek> = {
  SUN: 'sunday',
  MON: 'monday',
  TUE: 'tuesday',
  WED: 'wednesday',
  THU: 'thursday',
  FRI: 'friday',
  SAT: 'saturday',
  '1': 'sunday',
  '2': 'monday',
  '3': 'tuesday',
  '4': 'wednesday',
  '5': 'thursday',
  '6': 'friday',
  '7': 'saturday'
};

const quartzOrder: readonly DayOfWeek[] = ['sunday', 'monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday'];

function cronDayList(field: string): DayOfWeek[] | null {
  if (field === '*' || field === '?') {
    return [...weekdays];
  }
  const days = new Set<DayOfWeek>();
  for (const part of field.toUpperCase().split(',')) {
    const range = part.split('-');
    if (range.length === 2) {
      const first = cronDays[range[0] ?? ''];
      const last = cronDays[range[1] ?? ''];
      if (first === undefined || last === undefined) {
        return null;
      }
      const start = quartzOrder.indexOf(first);
      const end = quartzOrder.indexOf(last);
      if (end < start) {
        return null;
      }
      quartzOrder.slice(start, end + 1).forEach((day) => days.add(day));
    } else {
      const day = cronDays[part];
      if (day === undefined) {
        return null;
      }
      days.add(day);
    }
  }
  return weekdays.filter((day) => days.has(day));
}

export const maxTimesPerDay = 24;

export function timesOf(text: string): string[] {
  return text
    .split(/[,;\s]+/)
    .map((part) => part.trim())
    .filter((part) => part !== '');
}

function normalTime(text: string): string {
  const [hour, minute] = text.trim().split(':') as [string, string];
  return `${hour.padStart(2, '0')}:${minute}`;
}

export function timesProblem(text: string): 'invalid' | 'tooMany' | 'repeated' | null {
  const times = timesOf(text);
  if (times.length === 0 || times.some((time) => !validTime(time))) {
    return 'invalid';
  }
  if (times.length > maxTimesPerDay) {
    return 'tooMany';
  }
  return new Set(times.map(normalTime)).size !== times.length ? 'repeated' : null;
}

export interface SimpleSchedule {
  repeat: Exclude<ScheduleRepeat, 'cron'>;
  days: DayOfWeek[];
  at: string;
  interval: number;
}

export function simplifyCron(expression: string | null | undefined): SimpleSchedule | null {
  const fields = (expression ?? '').trim().split(/\s+/);
  if (fields.length < 6 || fields.length > 7) {
    return null;
  }
  const [second, minute, hour, dayOfMonth, month, dayOfWeek, year] = fields as [string, string, string, string, string, string, string | undefined];
  if (second !== '0' || !/^[*?]$/.test(dayOfMonth) || month !== '*' || (year !== undefined && year !== '*')) {
    return null;
  }
  const days = cronDayList(dayOfWeek);
  if (days === null || days.length === 0 || (dayOfMonth === '?' && dayOfWeek === '?')) {
    return null;
  }
  const number = (text: string, max: number): number | null => (/^\d{1,2}$/.test(text) && Number(text) <= max ? Number(text) : null);
  const minuteValue = number(minute, 59);
  const hourValue = number(hour, 23);
  if (minuteValue !== null && hourValue !== null) {
    return { repeat: 'on-days', days, at: `${pad(hourValue)}:${pad(minuteValue)}`, interval: 1 };
  }
  if (minuteValue !== null && /^\d{1,2}(,\d{1,2})+$/.test(hour)) {
    const hours = hour.split(',').map((part) => number(part, 23));
    if (hours.every((value) => value !== null)) {
      return { repeat: 'on-days', days, at: (hours as number[]).map((value) => `${pad(value)}:${pad(minuteValue)}`).join(', '), interval: 1 };
    }
  }
  const stepped = (text: string): { start: number; step: number } | null => {
    const match = /^(\d{1,2}|\*)\/(\d{1,2})$/.exec(text);
    if (match === null) {
      return null;
    }
    return { start: match[1] === '*' ? 0 : Number(match[1]), step: Number(match[2]) };
  };
  const hourStep = stepped(hour);
  if (minuteValue !== null && hourStep !== null && hourStep.step >= 1 && hourStep.step <= maxIntervalHours && hourStep.start < hourStep.step) {
    return { repeat: 'every-hours', days, at: `${pad(hourStep.start)}:${pad(minuteValue)}`, interval: hourStep.step };
  }
  const minuteStep = stepped(minute);
  if (hour === '*' && minuteStep !== null && minuteStep.step >= 1 && 60 % minuteStep.step === 0 && minuteStep.start < minuteStep.step) {
    return { repeat: 'every-minutes', days, at: `00:${pad(minuteStep.start)}`, interval: minuteStep.step };
  }
  return null;
}

const cronNames: Record<DayOfWeek, string> = { monday: 'MON', tuesday: 'TUE', wednesday: 'WED', thursday: 'THU', friday: 'FRI', saturday: 'SAT', sunday: 'SUN' };

export function cronOf(form: Pick<JobForm, 'repeat' | 'days' | 'at' | 'interval'>): string {
  if (form.repeat === 'on-days' && timesProblem(form.at) === null && form.days.length > 0) {
    const times = timesOf(form.at).map(normalTime).sort();
    const minutes = new Set(times.map((time) => Number(time.split(':')[1])));
    if (minutes.size === 1) {
      const dayList = form.days.length === 7 ? '*' : weekdays.filter((day) => form.days.includes(day)).map((day) => cronNames[day]).join(',');
      return `0 ${[...minutes][0]} ${times.map((time) => Number(time.split(':')[0])).join(',')} ? * ${dayList}`;
    }
    return '';
  }
  if (!validTime(form.at) || form.days.length === 0) {
    return '';
  }
  const [hour, minute] = form.at.trim().split(':').map(Number) as [number, number];
  const days = form.days.length === 7 ? '*' : weekdays.filter((day) => form.days.includes(day)).map((day) => cronNames[day]).join(',');
  const interval = wholeNumber(form.interval) ?? 0;
  switch (form.repeat) {
    case 'every-hours':
      return interval >= 1 && interval <= maxIntervalHours ? `0 ${minute} ${hour % interval}/${interval} ? * ${days}` : '';
    case 'every-minutes':
      return interval >= 1 && 60 % interval === 0 ? `0 ${minute % interval}/${interval} * ? * ${days}` : '';
    case 'on-days':
      return `0 ${minute} ${hour} ? * ${days}`;
    default:
      return '';
  }
}

export function backupsPerDay(form: Pick<JobForm, 'repeat' | 'at' | 'interval'>): number | null {
  if (form.repeat === 'on-days') {
    return timesProblem(form.at) === null ? new Set(timesOf(form.at).map(normalTime)).size : null;
  }
  const interval = wholeNumber(form.interval) ?? 0;
  if (form.repeat === 'every-hours' && validTime(form.at) && interval >= 1 && interval <= maxIntervalHours) {
    const first = Number(form.at.trim().split(':')[0]) % interval;
    return Math.floor((23 - first) / interval) + 1;
  }
  if (form.repeat === 'every-minutes' && interval >= 1 && 60 % interval === 0) {
    return (60 / interval) * 24;
  }
  return null;
}

export function backupTimes(form: Pick<JobForm, 'repeat' | 'at' | 'interval'>): string[] | null {
  if (form.repeat === 'on-days') {
    return timesProblem(form.at) === null ? [...new Set(timesOf(form.at).map(normalTime))].sort() : null;
  }
  const interval = wholeNumber(form.interval) ?? 0;
  if (form.repeat === 'every-hours' && validTime(form.at) && interval >= 1 && interval <= maxIntervalHours) {
    const minute = normalTime(form.at).split(':')[1]!;
    const first = Number(form.at.trim().split(':')[0]) % interval;
    return Array.from({ length: Math.floor((23 - first) / interval) + 1 }, (_, run) => `${String(first + run * interval).padStart(2, '0')}:${minute}`);
  }
  return null;
}

export function retentionForm(policy: RetentionPolicy | null | undefined): RetentionForm | null {
  return policy === null || policy === undefined ? null : retentionFieldsOf(policy);
}

export function formOf(job: Job): JobForm {
  const schedule = job.schedule;
  const simple = schedule.repeat === 'cron' ? simplifyCron(schedule.cron) : null;
  const repeat: ScheduleRepeat = simple?.repeat ?? schedule.repeat ?? 'on-days';
  return {
    name: job.name,
    kind: asJobKind(job.kind),
    cover: asJobCover(job.unit),
    enabled: job.enabled,
    repeat,
    days: simple?.days ?? (schedule.days.length === 0 ? [...weekdays] : weekdays.filter((day) => schedule.days.includes(day))),
    at: simple?.at ?? (repeat === 'on-days' && (schedule.times?.length ?? 0) > 1 ? (schedule.times ?? []).join(', ') : schedule.at),
    interval: String(simple?.interval ?? Math.max(1, schedule.interval)),
    cron: repeat === 'cron' ? (schedule.cron ?? '') : '',
    scope: job.scope.mode,
    databases: [...job.scope.databases],
    parallelism: job.parallelism,
    onlyInWindow: job.rules.onlyInWindow,
    verifyAfterBackup: job.rules.verifyAfterBackup,
    fullWhenChainBroken: job.rules.fullWhenChainBroken,
    runMissedStart: job.rules.runMissedStart,
    copyOnly: job.rules.copyOnly ?? null,
    retryAttempts: job.retry.attempts,
    retryDelay: job.retry.delayMinutes,
    alertAfter: job.alertAfterMinutes ?? null,
    stopAfter: job.stopAfterMinutes ?? null,
    targets: job.targets.length === 0 ? null : job.targets.map((target) => ({ targetId: target.targetId, enabled: target.enabled, retention: retentionForm(target.retention) }))
  };
}

export const kindDefaults: Record<JobKind, { repeat: ScheduleRepeat; at: string; interval: string; alertAfter: number }> = {
  full: { repeat: 'on-days', at: '03:00', interval: '1', alertAfter: 1560 },
  differential: { repeat: 'every-hours', at: '00:00', interval: '6', alertAfter: 480 },
  log: { repeat: 'every-minutes', at: '00:00', interval: '15', alertAfter: 60 }
};

export function newJobForm(kind: JobKind, name: string, eligibleScope: boolean, covers: readonly JobCover[] = ['database']): JobForm {
  const defaults = kindDefaults[kind];
  return {
    name,
    kind,
    cover: covers[0] ?? 'database',
    enabled: true,
    repeat: defaults.repeat,
    days: [...weekdays],
    at: defaults.at,
    interval: defaults.interval,
    cron: '',
    scope: kind !== 'full' && eligibleScope ? 'eligible' : 'all',
    databases: [],
    parallelism: 1,
    onlyInWindow: false,
    verifyAfterBackup: true,
    fullWhenChainBroken: true,
    runMissedStart: false,
    copyOnly: null,
    retryAttempts: 0,
    retryDelay: 0,
    alertAfter: defaults.alertAfter,
    stopAfter: null,
    targets: null
  };
}

export function withKind(form: JobForm, kind: JobKind, scheduleTouched: boolean, eligibleScope: boolean, covers: readonly JobCover[] = ['database']): JobForm {
  const cover = covers.includes(form.cover) ? form.cover : (covers[0] ?? 'database');
  const next: JobForm = { ...form, kind, cover, copyOnly: kind === 'full' ? form.copyOnly : form.copyOnly === true ? false : form.copyOnly };
  if (!scheduleTouched) {
    const defaults = kindDefaults[kind];
    next.repeat = defaults.repeat;
    next.at = defaults.at;
    next.interval = defaults.interval;
    next.days = [...weekdays];
    next.alertAfter = defaults.alertAfter;
    next.scope = kind !== 'full' && eligibleScope ? 'eligible' : form.scope === 'eligible' ? 'all' : form.scope;
  } else if (form.scope === 'eligible' && !eligibleScope) {
    next.scope = 'all';
  }
  return next;
}

export function uniqueName(name: string, existing: readonly string[]): string {
  const taken = new Set(existing.map((value) => value.trim().normalize('NFKC').toLowerCase()));
  if (!taken.has(name.trim().normalize('NFKC').toLowerCase())) {
    return name;
  }
  for (let index = 2; ; index++) {
    const candidate = `${name} ${index}`;
    if (!taken.has(candidate.normalize('NFKC').toLowerCase())) {
      return candidate;
    }
  }
}

function retentionRequest(form: RetentionForm): RetentionRequest {
  return retentionRequestOf(form);
}

export function scheduleRequest(form: Pick<JobForm, 'repeat' | 'days' | 'at' | 'interval' | 'cron'>): JobScheduleRequest {
  if (form.repeat === 'cron') {
    return { repeat: 'cron', cron: form.cron.trim() };
  }
  if (form.repeat === 'on-days') {
    const times = timesOf(form.at);
    return { repeat: 'on-days', days: [...form.days], at: times[0] ?? form.at.trim(), times, interval: 1 };
  }
  return {
    repeat: form.repeat,
    days: [...form.days],
    at: form.at.trim(),
    interval: wholeNumber(form.interval) ?? 0
  };
}

export function toJobRequest(form: JobForm, id: string | null = null): JobRequest {
  const request: JobRequest = {
    name: form.name.trim(),
    kind: form.kind,
    unit: form.cover,
    enabled: form.enabled,
    schedule: scheduleRequest(form),
    scope: { mode: form.scope, databases: form.scope === 'chosen' ? [...form.databases] : [] },
    parallelism: form.parallelism,
    rules: {
      onlyInWindow: form.onlyInWindow,
      verifyAfterBackup: form.verifyAfterBackup,
      fullWhenChainBroken: form.fullWhenChainBroken,
      runMissedStart: form.runMissedStart,
      copyOnly: form.copyOnly
    },
    retry: { attempts: form.retryAttempts, delayMinutes: form.retryDelay },
    targets: (form.targets ?? []).map((target) => ({ targetId: target.targetId, enabled: target.enabled, retention: target.retention === null ? null : retentionRequest(target.retention) }))
  };
  if (form.stopAfter === null) {
    request.clearStopAfter = true;
  } else {
    request.stopAfterMinutes = form.stopAfter;
  }
  if (form.alertAfter === null) {
    request.clearAlertAfter = true;
  } else {
    request.alertAfterMinutes = form.alertAfter;
  }
  if (id !== null) {
    request.id = id;
  }
  return request;
}

function comparable(form: JobForm, withEnabled: boolean): string {
  const { enabled, ...rest } = form;
  return JSON.stringify(withEnabled ? { enabled, ...rest } : rest);
}

export function isDraftDirty(draft: Pick<JobDraft, 'base' | 'form'>): boolean {
  if (draft.base === null) {
    return true;
  }
  return comparable(draft.form, false) !== comparable(formOf(draft.base), false);
}

export function windowFormOf(window: BackupWindow | null | undefined): WindowForm | null {
  return window === null || window === undefined ? null : { days: weekdays.filter((day) => window.days.includes(day)), from: window.from, to: window.to };
}

export function objectiveFormOf(objective: Objective | null | undefined): ObjectiveForm {
  return {
    loss: objective?.maxDataLossMinutes == null ? '' : String(objective.maxDataLossMinutes),
    downtime: objective?.maxDowntimeMinutes == null ? '' : String(objective.maxDowntimeMinutes)
  };
}

export function sameWindow(a: WindowForm | null, b: WindowForm | null): boolean {
  return JSON.stringify(a) === JSON.stringify(b);
}

export function sameObjective(a: ObjectiveForm, b: ObjectiveForm): boolean {
  return a.loss.trim() === b.loss.trim() && a.downtime.trim() === b.downtime.trim();
}

export function objectiveRequest(form: ObjectiveForm): { maxDataLossMinutes: number | null; maxDowntimeMinutes: number | null } {
  return {
    maxDataLossMinutes: form.loss.trim() === '' ? null : (wholeNumber(form.loss) ?? -1),
    maxDowntimeMinutes: form.downtime.trim() === '' ? null : (wholeNumber(form.downtime) ?? -1)
  };
}

export type SaveStep =
  | { kind: 'window'; window: WindowForm | null }
  | { kind: 'objective'; objective: ObjectiveForm }
  | { kind: 'update'; key: string }
  | { kind: 'create'; key: string };

export interface SaveInput {
  drafts: readonly Pick<JobDraft, 'key' | 'base' | 'form'>[];
  window: { form: WindowForm | null; base: WindowForm | null };
  objective: { form: ObjectiveForm; base: ObjectiveForm };
}

export function savePlan(input: SaveInput): SaveStep[] {
  const steps: SaveStep[] = [];
  if (!sameWindow(input.window.form, input.window.base)) {
    steps.push({ kind: 'window', window: input.window.form });
  }
  if (!sameObjective(input.objective.form, input.objective.base)) {
    steps.push({ kind: 'objective', objective: input.objective.form });
  }
  for (const draft of input.drafts) {
    if (draft.base !== null && isDraftDirty(draft)) {
      steps.push({ kind: 'update', key: draft.key });
    }
  }
  for (const draft of input.drafts) {
    if (draft.base === null) {
      steps.push({ kind: 'create', key: draft.key });
    }
  }
  return steps;
}

export function isPaneDirty(input: SaveInput): boolean {
  return savePlan(input).length > 0;
}

export function validateJob(form: JobForm, units: readonly JobUnit[] | null): FieldIssue[] {
  const issues: FieldIssue[] = [];
  const name = form.name.trim();
  if (name === '') {
    issues.push({ field: 'name', key: 'jobs.issue.nameRequired' });
  } else if (name.length > maxNameLength) {
    issues.push({ field: 'name', key: 'jobs.issue.nameTooLong', params: { max: maxNameLength } });
  }
  if (form.repeat === 'cron') {
    if (form.cron.trim() === '') {
      issues.push({ field: 'schedule.cron', key: 'jobs.issue.cronRequired' });
    }
  } else {
    if (form.days.length === 0) {
      issues.push({ field: 'schedule.days', key: 'jobs.issue.daysRequired' });
    }
    const timeProblem = form.repeat === 'on-days' ? timesProblem(form.at) : validTime(form.at) ? null : 'invalid';
    if (timeProblem !== null) {
      issues.push({ field: 'schedule.at', key: timeProblem === 'tooMany' ? 'jobs.issue.timesTooMany' : timeProblem === 'repeated' ? 'jobs.issue.timesRepeated' : 'jobs.issue.timeInvalid', params: { max: maxTimesPerDay } });
    }
    if (form.repeat !== 'on-days') {
      const max = form.repeat === 'every-hours' ? maxIntervalHours : maxIntervalMinutes;
      const value = wholeNumber(form.interval);
      if (value === null || value < 1 || value > max) {
        issues.push({ field: 'schedule.interval', key: 'jobs.issue.intervalRange', params: { max } });
      }
    }
  }
  if (form.scope === 'chosen' && form.databases.length === 0 && (units === null || units.length > 0)) {
    issues.push({ field: 'scope.databases', key: 'jobs.issue.databasesRequired' });
  }
  (form.targets ?? []).forEach((target, index) => {
    if (target.retention !== null) {
      const problem = retentionProblem(target.retention);
      if (problem !== null) {
        issues.push({ field: `targets[${index}].retention`, key: problem === 'invalid' ? 'jobs.issue.retentionInvalid' : problem === 'daysRange' ? 'jobs.issue.retentionDays' : 'jobs.issue.retentionEmpty' });
      }
    }
  });
  return issues;
}

export function validateWindow(form: WindowForm | null): FieldIssue[] {
  if (form === null) {
    return [];
  }
  const issues: FieldIssue[] = [];
  if (form.days.length === 0) {
    issues.push({ field: 'window.days', key: 'jobs.issue.daysRequired' });
  }
  if (!validTime(form.from) || !validTime(form.to)) {
    issues.push({ field: 'window.from', key: 'jobs.issue.timeInvalid' });
  } else if (form.from.trim() === form.to.trim()) {
    issues.push({ field: 'window.from', key: 'jobs.issue.windowEmpty' });
  }
  return issues;
}

export function validateObjective(form: ObjectiveForm): FieldIssue[] {
  const issues: FieldIssue[] = [];
  for (const [field, value] of [
    ['objective.maxDataLossMinutes', form.loss],
    ['objective.maxDowntimeMinutes', form.downtime]
  ] as const) {
    if (value.trim() === '') {
      continue;
    }
    const number = wholeNumber(value);
    if (number === null || number < 1 || number > maxObjectiveMinutes) {
      issues.push({ field, key: 'jobs.issue.objectiveRange', params: { max: maxObjectiveMinutes } });
    }
  }
  return issues;
}

export function evaluationRequest(drafts: readonly Pick<JobDraft, 'base' | 'form'>[], window: WindowForm | null, objective: ObjectiveForm): PlanEvaluationRequest {
  const request: PlanEvaluationRequest = {
    jobs: drafts.map((draft) => toJobRequest(draft.form, draft.base?.id ?? null)),
    objective: objectiveRequest(objective)
  };
  if (window !== null && validateWindow(window).length === 0) {
    request.window = { days: [...window.days], from: window.from.trim(), to: window.to.trim() };
  }
  return request;
}

export function stripJobPrefix(field: string): { index: number | null; field: string } {
  const match = /^jobs\[(\d+)\]\.(.+)$/.exec(field);
  return match === null ? { index: null, field } : { index: Number(match[1]), field: match[2] ?? '' };
}

export function listText(items: readonly string[], language: string): string {
  if (items.length <= 1) {
    return items.join('');
  }
  return new Intl.ListFormat(language, { style: 'long', type: 'conjunction' }).format(items);
}

export function daysText(days: readonly DayOfWeek[], kit: TextKit): string {
  const sorted = weekdays.filter((day) => days.includes(day));
  if (sorted.length === 7) {
    return kit.t('jobs.days.every');
  }
  const first = weekdays.indexOf(sorted[0] ?? 'monday');
  const contiguous = sorted.length > 2 && sorted.every((day, index) => weekdays.indexOf(day) === first + index);
  if (contiguous) {
    return kit.t('jobs.days.range', { first: kit.t(`day.short.${sorted[0]}`), last: kit.t(`day.short.${sorted[sorted.length - 1]}`) });
  }
  return listText(
    sorted.map((day) => kit.t(`day.short.${day}`)),
    kit.language
  );
}

export interface ScheduleShape {
  repeat?: ScheduleRepeat | null;
  days: readonly DayOfWeek[];
  at: string;
  interval: number | string;
  cron?: string | null;
}

export function scheduleText(schedule: ScheduleShape, kit: TextKit): string {
  let shape: ScheduleShape = schedule;
  if (schedule.repeat === 'cron') {
    const simple = simplifyCron(schedule.cron);
    if (simple === null) {
      return kit.t('jobs.runs.cron', { cron: (schedule.cron ?? '').trim() });
    }
    shape = simple;
  }
  const days = shape.days.length === 0 ? [...weekdays] : shape.days;
  const all = days.length === 7;
  const daysPart = daysText(days, kit);
  const interval = typeof shape.interval === 'number' ? shape.interval : (wholeNumber(shape.interval) ?? 0);
  switch (shape.repeat) {
    case 'every-hours': {
      const text = kit.plural('jobs.runs.hours', interval, { time: shape.at });
      return all ? text : kit.t('jobs.runs.onDays', { text, days: daysPart });
    }
    case 'every-minutes': {
      const text = shape.at === '00:00' ? kit.plural('jobs.runs.minutes', interval) : kit.plural('jobs.runs.minutesFrom', interval, { time: shape.at });
      return all ? text : kit.t('jobs.runs.onDays', { text, days: daysPart });
    }
    default: {
      const time = listText(timesOf(shape.at), kit.language);
      return all ? kit.t('jobs.runs.daily', { time }) : kit.t('jobs.runs.days', { days: daysPart, time });
    }
  }
}

export function formSchedule(form: Pick<JobForm, 'repeat' | 'days' | 'at' | 'interval' | 'cron'>): ScheduleShape {
  return { repeat: form.repeat, days: form.days, at: form.at, interval: form.interval, cron: form.cron };
}

export function quantity(seconds: number, kit: TextKit): string {
  if (!Number.isFinite(seconds) || seconds < 0) {
    return '';
  }
  if (seconds < 60) {
    return kit.t('jobs.unit.seconds', { count: Math.max(1, Math.round(seconds)) });
  }
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) {
    return kit.t('jobs.unit.minutes', { count: minutes });
  }
  if (minutes < 48 * 60) {
    const hours = Math.floor(minutes / 60);
    const rest = minutes % 60;
    return rest === 0 ? kit.t('jobs.unit.hours', { count: hours }) : `${kit.t('jobs.unit.hours', { count: hours })} ${kit.t('jobs.unit.minutes', { count: rest })}`;
  }
  const days = Math.floor(minutes / 1440);
  const hours = Math.round((minutes % 1440) / 60);
  return hours === 0 ? kit.t('jobs.unit.days', { count: days }) : `${kit.t('jobs.unit.days', { count: days })} ${kit.t('jobs.unit.hours', { count: hours })}`;
}

export function longMinutes(minutes: number, kit: TextKit): string {
  if (minutes < 60) {
    return kit.plural('jobs.long.minutes', minutes);
  }
  if (minutes % 1440 === 0 && minutes >= 2 * 1440) {
    return kit.plural('jobs.long.days', minutes / 1440);
  }
  if (minutes % 60 === 0) {
    return kit.plural('jobs.long.hours', minutes / 60);
  }
  return `${kit.plural('jobs.long.hours', Math.floor(minutes / 60))} ${kit.plural('jobs.long.minutes', minutes % 60)}`;
}

export interface Choice<T> {
  value: T;
  label: string;
}

const alertPresets: readonly (number | null)[] = [null, 60, 120, 360, 720, 1560, 2880, 10080];
const stopPresets: readonly (number | null)[] = [null, 60, 180, 360, 720, 1440];
const retryPresets: readonly [number, number][] = [
  [0, 0],
  [1, 5],
  [3, 10],
  [5, 15]
];

function withCurrent<T>(presets: readonly T[], current: T, same: (a: T, b: T) => boolean): T[] {
  return presets.some((preset) => same(preset, current)) ? [...presets] : [...presets, current];
}

export function alertChoices(current: number | null, kit: TextKit): Choice<number | null>[] {
  return withCurrent(alertPresets, current, (a, b) => a === b)
    .sort((a, b) => (a ?? -1) - (b ?? -1))
    .map((value) => ({ value, label: value === null ? kit.t('jobs.alert.never') : longMinutes(value, kit) }));
}

export function stopChoices(current: number | null, kit: TextKit): Choice<number | null>[] {
  return withCurrent(stopPresets, current, (a, b) => a === b)
    .sort((a, b) => (a ?? -1) - (b ?? -1))
    .map((value) => ({ value, label: value === null ? kit.t('jobs.stop.never') : longMinutes(value, kit) }));
}

export function retryText(attempts: number, delay: number, kit: TextKit): string {
  if (attempts === 0) {
    return kit.t('jobs.retry.none');
  }
  const wait = longMinutes(delay, kit);
  return attempts === 1 ? kit.t('jobs.retry.once', { delay: wait }) : kit.t('jobs.retry.times', { count: attempts, delay: wait });
}

export function retryChoices(attempts: number, delay: number, kit: TextKit): Choice<string>[] {
  return withCurrent<[number, number]>(retryPresets, [attempts, delay], (a, b) => a[0] === b[0] && (a[0] === 0 || a[1] === b[1]))
    .sort((a, b) => a[0] - b[0] || a[1] - b[1])
    .map(([count, wait]) => ({ value: `${count}:${count === 0 ? 0 : wait}`, label: retryText(count, wait, kit) }));
}

export function kindName(kind: BackupKind, kit: TextKit): string {
  return kit.t(`jobs.kind.${asJobKind(kind)}`);
}

export function unitsInScope(form: Pick<JobForm, 'kind' | 'scope' | 'databases'>, units: readonly JobUnit[]): JobUnit[] {
  const eligible = (unit: JobUnit): boolean => !unit.ineligible.some((entry) => entry.kind === form.kind);
  switch (form.scope) {
    case 'eligible':
      return units.filter(eligible);
    case 'chosen':
      return units.filter((unit) => resolveNames(form.databases, units.map((other) => other.name)).has(unit.name) && eligible(unit));
    default:
      return [...units];
  }
}

export function supportedKinds(kinds: readonly JobKindOption[]): JobKind[] {
  return kinds.filter((option) => option.supported).map((option) => asJobKind(option.kind));
}

export interface Segment {
  left: number;
  width: number;
}

export const minimumBarPercent = 0.25;
const round = (value: number): number => Math.round(value * 1000) / 1000;

export function segmentsOf(ranges: readonly { start: number; end: number }[], from: number, to: number, minimum = minimumBarPercent): Segment[] {
  const span = to - from;
  if (!(span > 0)) {
    return [];
  }
  const pieces = ranges
    .map((range) => {
      const left = Math.max(0, ((range.start - from) / span) * 100);
      const right = Math.min(100, ((range.end - from) / span) * 100);
      return { left, right: Math.min(100, Math.max(right, left + minimum)) };
    })
    .filter((piece) => piece.left < 100 && piece.right > 0)
    .sort((a, b) => a.left - b.left);
  const merged: { left: number; right: number }[] = [];
  for (const piece of pieces) {
    const last = merged[merged.length - 1];
    if (last !== undefined && piece.left <= last.right + 0.05) {
      last.right = Math.max(last.right, piece.right);
    } else {
      merged.push({ ...piece });
    }
  }
  return merged.map((piece) => ({ left: round(piece.left), width: round(piece.right - piece.left) }));
}

export function laneSegments(lane: Pick<WeekLane, 'starts' | 'averageDurationSeconds'>, from: string, to: string): Segment[] {
  const duration = (lane.averageDurationSeconds ?? 0) * 1000;
  return segmentsOf(
    lane.starts.map((start) => {
      const time = Date.parse(start);
      return { start: time, end: time + duration };
    }),
    Date.parse(from),
    Date.parse(to)
  );
}

export function rangeSegments(ranges: readonly TimeRange[], from: string, to: string): Segment[] {
  return segmentsOf(
    ranges.map((range) => ({ start: Date.parse(range.startUtc), end: Date.parse(range.endUtc) })),
    Date.parse(from),
    Date.parse(to),
    0
  );
}

export function weekAxis(kit: TextKit): string[] {
  return [...weekdays, 'monday' as DayOfWeek].map((day) => kit.t(`day.short.${day}`));
}

export function windowText(window: WindowForm | BackupWindow, kit: TextKit): string {
  return kit.t('jobs.window.text', { from: window.from, to: window.to, days: daysText(window.days, kit) });
}

export function laneDescription(lane: Pick<WeekLane, 'kind' | 'averageDurationSeconds' | 'runsAveraged' | 'starts'>, runs: string, kit: TextKit): string {
  const kind = kindName(lane.kind, kit);
  if (lane.starts.length === 0) {
    return kit.t('jobs.lane.noStarts', { kind });
  }
  if (lane.averageDurationSeconds == null) {
    return kit.t('jobs.lane.unknown', { kind, runs });
  }
  return kit.t('jobs.lane.known', { kind, runs, duration: quantity(lane.averageDurationSeconds, kit) });
}

export interface Sentence {
  template: string;
  values: Record<string, string>;
  tone: Tone;
}

export function weekSentences(week: WeekPlan, hasWindow: boolean, zone: string, kit: TextKit): Sentence[] {
  const sentences: Sentence[] = [];
  const say = (template: string, values: Record<string, string> = {}, tone: Tone = 'none'): void => {
    sentences.push({ template, values, tone });
  };
  if (week.fulls.length === 0) {
    say(kit.t('jobs.week.noFull'), {}, week.lanes.length > 0 ? 'warn' : 'none');
  }
  for (const full of week.fulls) {
    const job = full.jobName;
    if (full.typicalStart == null) {
      say(kit.t('jobs.week.fullNoStart', { job }));
      continue;
    }
    if (full.typicalEnd == null) {
      say(kit.t('jobs.week.fullUnknown', { job }), { start: full.typicalStart });
      continue;
    }
    const margin = full.marginBeforeWindowClosesMinutes;
    if (!hasWindow) {
      say(kit.t('jobs.week.fullEndsNoWindow', { job }), { end: full.typicalEnd });
    } else if (full.startsInsideWindow === false) {
      say(kit.t('jobs.week.fullStartsOutside', { job }), { start: full.typicalStart, end: full.typicalEnd }, 'warn');
    } else if (margin != null && margin >= 0) {
      say(kit.t('jobs.week.fullEnds', { job, margin: quantity(margin * 60, kit) }), { end: full.typicalEnd });
    } else if (margin != null) {
      say(kit.t('jobs.week.fullEndsLate', { job, margin: quantity(-margin * 60, kit) }), { end: full.typicalEnd }, 'warn');
    } else {
      say(kit.t('jobs.week.fullEndsNoWindow', { job }), { end: full.typicalEnd });
    }
  }
  if (week.sharedStaging.length === 0) {
    say(kit.t('jobs.week.noShared'));
  }
  const ownKnown = week.lanes.some((lane) => lane.averageDurationSeconds != null);
  for (const use of week.sharedStaging) {
    const overlap = week.overlaps.find((item) => item.otherSourceId === use.sourceId && item.otherJobId === use.jobId);
    const source = use.sourceName;
    if (overlap !== undefined) {
      say(kit.t('jobs.week.sharedOverlap', { source, job: overlap.jobName }), { start: use.typicalStart, end: use.typicalEnd ?? '', at: zonedWithDay(overlap.startUtc, zone, kit) }, 'warn');
    } else if (use.typicalEnd == null) {
      say(kit.t('jobs.week.sharedUnknown', { source }), { start: use.typicalStart });
    } else if (!ownKnown) {
      say(kit.t('jobs.week.sharedOwnUnknown', { source }), { start: use.typicalStart, end: use.typicalEnd });
    } else {
      say(kit.t('jobs.week.sharedClear', { source }), { start: use.typicalStart, end: use.typicalEnd });
    }
  }
  return sentences;
}

export function lossText(seconds: number | null | undefined, kit: TextKit): string {
  return seconds == null ? kit.t('jobs.give.unprotected') : quantity(seconds, kit);
}

export interface OutsideGroup {
  loss: number | null;
  reason: string;
  code: string;
  databases: string[];
}

export function outsideGroups(give: Pick<Give, 'outsideObjective'>): OutsideGroup[] {
  const groups: OutsideGroup[] = [];
  for (const entry of give.outsideObjective) {
    const code = entry.reason?.code ?? '';
    const loss = entry.worstCaseLossSeconds ?? null;
    const group = groups.find((item) => item.code === code && item.loss === loss);
    if (group === undefined) {
      groups.push({ loss, code, reason: entry.reason?.message ?? '', databases: [entry.database] });
    } else {
      group.databases.push(entry.database);
    }
  }
  return groups;
}

export function restoreText(longest: Give['longestRestore'], kit: TextKit): string {
  if (longest === null || longest === undefined) {
    return kit.t('jobs.give.noRestore');
  }
  const parts = [kit.plural('jobs.give.fulls', longest.fulls)];
  if (longest.differentials > 0) {
    parts.push(kit.plural('jobs.give.differentials', longest.differentials));
  }
  if (longest.logs > 0) {
    parts.push(kit.plural('jobs.give.logs', longest.logs));
  }
  return listText(parts, kit.language);
}

export function retentionText(policy: RetentionPolicy | null | undefined, kit: TextKit): string {
  if (policy === null || policy === undefined) {
    return '';
  }
  const tiers: [number | null | undefined, string][] = [
    [policy.keepDaily, 'daily'],
    [policy.keepWeekly, 'weekly'],
    [policy.keepMonthly, 'monthly'],
    [policy.keepYearly, 'yearly']
  ];
  const tiered = tiers.some(([value]) => value != null);
  if (tiered) {
    const perDay = policy.keepPerDay ?? 1;
    const parts = tiers
      .filter(([value]) => (value ?? 0) > 0)
      .map(([value, name]) => (name === 'daily' && perDay > 1 ? kit.plural('addTarget.retention.dailyMany', value ?? 0, { perDay }) : kit.plural(`addTarget.retention.${name}`, value ?? 0)));
    return parts.length === 0 ? kit.t('jobs.keep.newestOnly') : listText(parts, kit.language);
  }
  if (policy.keepLastPerUnit > 1) {
    return kit.t('jobs.keep.daysAndLast', { days: kit.plural('jobs.keep.days', policy.days), count: policy.keepLastPerUnit });
  }
  return kit.plural('jobs.keep.everyDays', policy.days);
}

export function reachText(policy: RetentionPolicy | null | undefined, kit: TextKit): string {
  if (policy === null || policy === undefined) {
    return '';
  }
  if (policy.keepYearly != null || policy.keepMonthly != null || policy.keepWeekly != null || policy.keepDaily != null) {
    if ((policy.keepYearly ?? 0) > 0) {
      return kit.plural('jobs.reach.years', policy.keepYearly ?? 0);
    }
    if ((policy.keepMonthly ?? 0) > 0) {
      return kit.plural('jobs.reach.months', policy.keepMonthly ?? 0);
    }
    if ((policy.keepWeekly ?? 0) > 0) {
      return kit.plural('jobs.reach.weeks', policy.keepWeekly ?? 0);
    }
    if ((policy.keepDaily ?? 0) > 0) {
      return kit.plural('jobs.reach.days', policy.keepDaily ?? 0);
    }
    return kit.t('jobs.keep.newestOnly');
  }
  return kit.plural('jobs.reach.days', policy.days);
}

export function lockText(lock: TargetKeep['lock'], kit: TextKit): string {
  if (!lock.supported) {
    return kit.t('jobs.lock.unsupported');
  }
  if (lock.days == null) {
    return kit.t('jobs.lock.notSet');
  }
  return kit.t('jobs.lock.days', { days: kit.plural('jobs.long.days', lock.days), kind: kit.t(`jobs.lock.kind.${lock.kind === 'immutability-policy' ? 'immutability-policy' : 'object-lock'}`) });
}

export function materializeTargets(form: JobForm, rows: readonly TargetKeep[]): TargetEntry[] {
  if (form.targets !== null) {
    return form.targets.map((target) => ({ ...target, retention: target.retention === null ? null : { ...target.retention } }));
  }
  return rows.map((row) => ({ targetId: row.targetId, enabled: row.usedByJob, retention: null }));
}

export interface ZonedParts {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
  weekday: DayOfWeek;
}

const formatters = new Map<string, Intl.DateTimeFormat>();
const shortDays: Record<string, DayOfWeek> = { Mon: 'monday', Tue: 'tuesday', Wed: 'wednesday', Thu: 'thursday', Fri: 'friday', Sat: 'saturday', Sun: 'sunday' };

function formatterFor(zone: string): Intl.DateTimeFormat {
  let formatter = formatters.get(zone);
  if (formatter === undefined) {
    formatter = new Intl.DateTimeFormat('en-US', {
      timeZone: zone,
      hourCycle: 'h23',
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      second: '2-digit',
      weekday: 'short'
    });
    formatters.set(zone, formatter);
  }
  return formatter;
}

export function zonedParts(value: number | string | Date, zone: string): ZonedParts {
  const time = value instanceof Date ? value.getTime() : typeof value === 'string' ? Date.parse(value) : value;
  const parts = Object.fromEntries(formatterFor(zone).formatToParts(new Date(time)).map((part) => [part.type, part.value]));
  return {
    year: Number(parts.year),
    month: Number(parts.month),
    day: Number(parts.day),
    hour: Number(parts.hour) % 24,
    minute: Number(parts.minute),
    weekday: shortDays[parts.weekday ?? 'Mon'] ?? 'monday'
  };
}

function offsetAt(time: number, zone: string): number {
  const parts = zonedParts(time, zone);
  const local = Date.UTC(parts.year, parts.month - 1, parts.day, parts.hour, parts.minute);
  return local - Math.floor(time / 60_000) * 60_000;
}

export function zoneOffsetMinutes(value: number | string | Date, zone: string): number {
  const time = value instanceof Date ? value.getTime() : typeof value === 'string' ? Date.parse(value) : value;
  return Math.round(offsetAt(time, zone) / 60_000);
}

export function zonedToUtc(date: string, time: string, zone: string): Date | null {
  const dateMatch = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date.trim());
  if (dateMatch === null || !validTime(time)) {
    return null;
  }
  const [hours, minutes] = time.trim().split(':').map(Number) as [number, number];
  const local = Date.UTC(Number(dateMatch[1]), Number(dateMatch[2]) - 1, Number(dateMatch[3]), hours, minutes);
  if (Number.isNaN(local)) {
    return null;
  }
  const first = local - offsetAt(local, zone);
  const second = local - offsetAt(first, zone);
  return new Date(second);
}

export function zonedDate(value: number | string | Date, zone: string): string {
  const parts = zonedParts(value, zone);
  return `${parts.year}-${pad(parts.month)}-${pad(parts.day)}`;
}

export function zonedTime(value: number | string | Date, zone: string): string {
  const parts = zonedParts(value, zone);
  return `${pad(parts.hour)}:${pad(parts.minute)}`;
}

export function zonedShort(value: string | null | undefined, zone: string): string {
  if (value === null || value === undefined || value === '' || Number.isNaN(Date.parse(value))) {
    return '';
  }
  const parts = zonedParts(value, zone);
  return `${pad(parts.month)}-${pad(parts.day)} ${pad(parts.hour)}:${pad(parts.minute)}`;
}

const missedStartKeys: Readonly<Record<string, string>> = {
  'job.start-too-late': 'jobs.result.missed.tooLate',
  'job.previous-run-running': 'jobs.result.missed.stillRunning'
};

export function missedStartText(missed: Pick<JobMissedStart, 'code' | 'message' | 'scheduledUtc'>, zone: string, kit: TextKit): string {
  const time = zonedShort(missed.scheduledUtc, zone);
  const key = missedStartKeys[missed.code];
  return key === undefined ? kit.t('jobs.result.missedStart', { time, reason: missed.message }) : kit.t(key, { time });
}

export function zonedWithDay(value: string, zone: string, kit: TextKit): string {
  const parts = zonedParts(value, zone);
  return `${kit.t(`day.short.${parts.weekday}`)} ${pad(parts.month)}-${pad(parts.day)} ${pad(parts.hour)}:${pad(parts.minute)}`;
}

export function localWithDay(local: string, kit: TextKit): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(local);
  if (match === null) {
    return local;
  }
  const weekday = quartzOrder[new Date(Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]))).getUTCDay()] ?? 'monday';
  return `${kit.t(`day.short.${weekday}`)} ${match[2]}-${match[3]} ${match[4]}:${match[5]}`;
}

export function offsetText(minutes: number): string {
  const sign = minutes < 0 ? '-' : '+';
  const absolute = Math.abs(minutes);
  return `UTC${sign}${pad(Math.floor(absolute / 60))}:${pad(absolute % 60)}`;
}

export function observesDaylightSaving(zone: string, year: number): boolean {
  return zoneOffsetMinutes(Date.UTC(year, 0, 15), zone) !== zoneOffsetMinutes(Date.UTC(year, 6, 15), zone);
}

export interface JobResult {
  text: string;
  tone: Tone;
}

export function jobResult(job: Pick<Job, 'lastRun' | 'runningOperationId'>, percent: number | null, kit: TextKit): JobResult {
  if (job.runningOperationId != null) {
    return { text: percent === null ? kit.t('jobs.result.running') : kit.t('jobs.result.runningPercent', { percent }), tone: 'run' };
  }
  const last = job.lastRun ?? null;
  if (last === null) {
    return { text: kit.t('jobs.result.never'), tone: 'none' };
  }
  const counted = (key: string, count: number): string => (last.total > 0 && count > 0 ? kit.plural(key, last.total, { failed: count }) : kit.t(`${key}.plain`));
  switch (last.outcome) {
    case 'succeeded':
      return { text: kit.t('jobs.result.succeeded'), tone: 'calm' };
    case 'completed-with-errors':
      return { text: counted('jobs.result.partial', last.failed + last.partial), tone: 'warn' };
    case 'failed':
      return { text: counted('jobs.result.failed', last.failed > 0 ? last.failed : last.total), tone: 'bad' };
    default:
      return { text: last.reason?.code === 'core.stop-after-reached' ? kit.t('jobs.result.stopped') : kit.t('jobs.result.cancelled'), tone: 'warn' };
  }
}

export function rowTint(job: Pick<Job, 'lastRun' | 'alert' | 'missedStart' | 'runningOperationId'> | null): Tone {
  if (job === null || job.runningOperationId != null) {
    return 'none';
  }
  const outcome = job.lastRun?.outcome ?? null;
  if (outcome === 'failed') {
    return 'bad';
  }
  if ((outcome !== null && outcome !== 'succeeded') || job.alert != null || job.missedStart != null || (job.lastRun?.fullInstead ?? 0) > 0) {
    return 'warn';
  }
  return 'none';
}

export function isFirstUse(jobs: readonly Pick<Job, 'id' | 'kind'>[]): boolean {
  return jobs.length === 1 && jobs[0]?.id === 'full' && jobs[0].kind === 'full';
}

export function worstLoss(give: Pick<Give, 'databases'>): number | null {
  const values = give.databases.map((entry) => entry.worstCaseLossSeconds);
  if (values.length === 0 || values.some((value) => value == null)) {
    return null;
  }
  return Math.max(...(values as number[]));
}

export function bestCovered(give: Pick<Give, 'databases'>, kind: JobKind): { loss: number; count: number } | null {
  const covered = give.databases.filter((entry) => entry.coveredBy.includes(kind) && entry.worstCaseLossSeconds != null);
  if (covered.length === 0) {
    return null;
  }
  const loss = Math.max(...covered.map((entry) => entry.worstCaseLossSeconds ?? 0));
  return { loss, count: covered.length };
}

export function pauseDefault(now: Date, zone: string): { date: string; time: string } {
  const tomorrow = new Date(now.getTime() + 86_400_000);
  const parts = zonedParts(tomorrow, zone);
  return { date: `${parts.year}-${pad(parts.month)}-${pad(parts.day)}`, time: `${pad(parts.hour)}:00` };
}
