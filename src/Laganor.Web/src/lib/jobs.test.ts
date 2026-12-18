import { describe, expect, it } from 'vitest';
import type { Job, JobKindOption, WeekPlan } from './api/types';
import { catalogs, translate, type Language } from './i18n.svelte';
import {
  coversFor,
  cronOf,
  formOf,
  isDraftDirty,
  jobResult,
  laneSegments,
  newJobForm,
  objectiveFormOf,
  quantity,
  rangeSegments,
  missedStartText,
  reachText,
  retentionText,
  backupTimes,
  backupsPerDay,
  rowTint,
  savePlan,
  scheduleRequest,
  scheduleText,
  simplifyCron,
  timesProblem,
  toJobRequest,
  weekSentences,
  withKind,
  zonedToUtc,
  type TextKit
} from './jobs';

function kit(language: Language): TextKit {
  const t = (key: string, params?: Record<string, string | number>): string => translate(catalogs[language], catalogs.en, key, params);
  return {
    t,
    plural: (key, count, params = {}) => t(`${key}.${new Intl.PluralRules(language).select(count) === 'one' ? 'one' : 'other'}`, { count, ...params }),
    language
  };
}

const en = kit('en');
const tr = kit('tr');

function job(overrides: Partial<Job> = {}): Job {
  return {
    id: 'full',
    sourceId: 'erp',
    name: 'Full backup',
    kind: 'full',
    enabled: true,
    schedule: { repeat: 'cron', days: [], at: '00:00', interval: 0, cron: '0 0 3 * * ?', canonical: '0 0 3 * * ?' },
    scope: { mode: 'all', databases: [] },
    parallelism: 1,
    rules: { onlyInWindow: false, verifyAfterBackup: true, fullWhenChainBroken: true, runMissedStart: false, copyOnly: null },
    retry: { attempts: 0, delayMinutes: 0 },
    stopAfterMinutes: null,
    alertAfterMinutes: null,
    targets: [],
    storedIn: [],
    databaseCount: 4,
    lastRun: null,
    lastSuccess: null,
    nextRunUtc: null,
    runningOperationId: null,
    alert: null,
    createdUtc: '2026-12-01T00:00:00Z',
    updatedUtc: '2026-12-01T00:00:00Z',
    version: 3,
    ...overrides
  };
}

describe('schedule text', () => {
  it('reads every kind of schedule in English', () => {
    expect(scheduleText({ repeat: 'on-days', days: [], at: '03:00', interval: 1 }, en)).toBe('Every day at 03:00');
    expect(scheduleText({ repeat: 'on-days', days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'], at: '22:30', interval: 1 }, en)).toBe('Mon to Fri at 22:30');
    expect(scheduleText({ repeat: 'on-days', days: ['monday', 'wednesday', 'friday'], at: '03:00', interval: 1 }, en)).toBe('Mon, Wed, and Fri at 03:00');
    expect(scheduleText({ repeat: 'every-hours', days: [], at: '00:00', interval: 6 }, en)).toBe('Every 6 hours from 00:00');
    expect(scheduleText({ repeat: 'every-hours', days: [], at: '02:00', interval: 1 }, en)).toBe('Every hour from 02:00');
    expect(scheduleText({ repeat: 'every-minutes', days: [], at: '00:00', interval: '15' }, en)).toBe('Every 15 minutes');
    expect(scheduleText({ repeat: 'every-minutes', days: ['saturday', 'sunday'], at: '00:05', interval: 30 }, en)).toBe('Every 30 minutes from 00:05, Sat and Sun');
    expect(scheduleText({ repeat: 'cron', days: [], at: '00:00', interval: 0, cron: '0 0 3 * * ?' }, en)).toBe('Every day at 03:00');
    expect(scheduleText({ repeat: 'cron', days: [], at: '00:00', interval: 0, cron: '0 0 0/6 ? * *' }, en)).toBe('Every 6 hours from 00:00');
    expect(scheduleText({ repeat: 'cron', days: [], at: '00:00', interval: 0, cron: '0 15 10 L * ?' }, en)).toBe('Cron: 0 15 10 L * ?');
  });

  it('reads the same schedules in Turkish', () => {
    expect(scheduleText({ repeat: 'on-days', days: [], at: '03:00', interval: 1 }, tr)).toBe('Her g\u00fcn saat 03:00');
    expect(scheduleText({ repeat: 'every-hours', days: [], at: '00:00', interval: 6 }, tr)).toBe('6 saatte bir, 00:00 ba\u015flang\u0131\u00e7l\u0131');
    expect(scheduleText({ repeat: 'every-minutes', days: [], at: '00:00', interval: 15 }, tr)).toBe('15 dakikada bir');
    expect(scheduleText({ repeat: 'on-days', days: ['monday', 'tuesday', 'wednesday'], at: '01:00', interval: 1 }, tr)).toContain('saat 01:00');
  });

  it('turns only cron expressions with the same starts into simple schedules', () => {
    expect(simplifyCron('0 30 2 ? * MON-FRI')).toEqual({ repeat: 'on-days', days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'], at: '02:30', interval: 1 });
    expect(simplifyCron('0 0 3/6 * * ?')).toEqual({ repeat: 'every-hours', days: expect.any(Array), at: '03:00', interval: 6 });
    expect(simplifyCron('0 0/15 * * * ?')?.repeat).toBe('every-minutes');
    expect(simplifyCron('0 0 5/5 * * ?')).toBeNull();
    expect(simplifyCron('0 0/7 * * * ?')).toBeNull();
    expect(simplifyCron('0 0 3 1 * ?')).toBeNull();
  });

  it('writes an equivalent cron expression when switching to cron', () => {
    expect(cronOf({ repeat: 'on-days', days: ['monday', 'friday'], at: '03:30', interval: '1' })).toBe('0 30 3 ? * MON,FRI');
    expect(cronOf({ repeat: 'every-hours', days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'], at: '03:00', interval: '6' })).toBe('0 0 3/6 ? * *');
    expect(cronOf({ repeat: 'every-minutes', days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'], at: '00:05', interval: '15' })).toBe('0 5/15 * ? * *');
    expect(cronOf({ repeat: 'every-minutes', days: ['monday'], at: '00:00', interval: '90' })).toBe('');
  });

  it('starts at several times of the chosen days', () => {
    const form = { repeat: 'on-days' as const, days: ['monday' as const], at: '22:00, 08:00 12:00;16:00', interval: '1', cron: '' };

    expect(scheduleRequest(form)).toEqual({ repeat: 'on-days', days: ['monday'], at: '22:00', times: ['22:00', '08:00', '12:00', '16:00'], interval: 1 });
    expect(cronOf(form)).toBe('0 0 8,12,16,22 ? * MON');
    expect(cronOf({ ...form, at: '08:00, 12:30' })).toBe('');
    expect(scheduleText({ repeat: 'on-days', days: [], at: '08:00, 12:00, 16:00', interval: 1 }, en)).toBe('Every day at 08:00, 12:00, and 16:00');
    expect(simplifyCron('0 0 8,12,16,22 ? * *')).toEqual({ repeat: 'on-days', days: expect.any(Array), at: '08:00, 12:00, 16:00, 22:00', interval: 1 });
    expect(formOf(job({ schedule: { repeat: 'on-days', days: ['monday'], at: '08:00', times: ['08:00', '16:00'], interval: 1, cron: null, canonical: '0 0 8,16 ? * MON' } })).at).toBe('08:00, 16:00');
  });

  it('names what is wrong with the times', () => {
    expect(timesProblem('08:00, 25:00')).toBe('invalid');
    expect(timesProblem('')).toBe('invalid');
    expect(timesProblem('8:00, 08:00')).toBe('repeated');
    expect(timesProblem(Array.from({ length: 25 }, (_, i) => `00:${String(i).padStart(2, '0')}`).join(','))).toBe('tooMany');
    expect(timesProblem('08:00, 16:00')).toBeNull();
  });

  it('spells out what each row of a calendar rule keeps', () => {
    expect(retentionText({ days: 0, keepLastPerUnit: 0, keepDaily: 7, keepWeekly: 0, keepMonthly: 12, keepYearly: 1, keepPerDay: null }, en)).toBe(
      'newest backup of each of the last 7 days, first backup of each of the last 12 months, and first backup of this year'
    );
    expect(retentionText({ days: 0, keepLastPerUnit: 0, keepDaily: 0, keepWeekly: 0, keepMonthly: 0, keepYearly: 0, keepPerDay: null }, en)).toBe('Only the newest backup');
  });

  it('counts the backups a job takes on each day it runs', () => {
    expect(backupsPerDay({ repeat: 'on-days', at: '03:00, 09:00, 15:00, 21:00', interval: '' })).toBe(4);
    expect(backupsPerDay({ repeat: 'on-days', at: '03:00', interval: '' })).toBe(1);
    expect(backupsPerDay({ repeat: 'on-days', at: '25:00', interval: '' })).toBeNull();
    expect(backupsPerDay({ repeat: 'every-hours', at: '03:00', interval: '6' })).toBe(4);
    expect(backupsPerDay({ repeat: 'every-hours', at: '00:30', interval: '5' })).toBe(5);
    expect(backupsPerDay({ repeat: 'every-minutes', at: '00:00', interval: '15' })).toBe(96);
    expect(backupsPerDay({ repeat: 'cron', at: '', interval: '' })).toBeNull();
  });

  it('lists the times of the backups a job takes on a day it runs', () => {
    expect(backupTimes({ repeat: 'on-days', at: '21:00, 3:00, 09:00, 15:00', interval: '' })).toEqual(['03:00', '09:00', '15:00', '21:00']);
    expect(backupTimes({ repeat: 'every-hours', at: '00:30', interval: '5' })).toEqual(['00:30', '05:30', '10:30', '15:30', '20:30']);
    expect(backupTimes({ repeat: 'every-hours', at: '08:00', interval: '6' })).toEqual(['02:00', '08:00', '14:00', '20:00']);
    expect(backupTimes({ repeat: 'every-minutes', at: '00:00', interval: '15' })).toBeNull();
    expect(backupTimes({ repeat: 'on-days', at: '25:00', interval: '' })).toBeNull();
  });

  it('names how many backups of each day the daily row keeps', () => {
    const policy = { days: 0, keepLastPerUnit: 0, keepDaily: 3, keepWeekly: 2, keepMonthly: 0, keepYearly: 0, keepPerDay: 2 };

    expect(retentionText(policy, en)).toBe('newest 2 backups of each of the last 3 days and first backup of each of the last 2 weeks');
    expect(reachText({ ...policy, keepWeekly: 0 }, en)).toBe('3 days back');
  });

  it('describes a day rule that keeps every backup of the last days', () => {
    expect(retentionText({ days: 30, keepLastPerUnit: 1, keepDaily: null, keepWeekly: null, keepMonthly: null, keepYearly: null, keepPerDay: null }, en)).toBe('every backup of the last 30 days');
    expect(retentionText({ days: 14, keepLastPerUnit: 7, keepDaily: null, keepWeekly: null, keepMonthly: null, keepYearly: null, keepPerDay: null }, en)).toBe('14 days, at least the last 7 per database');
  });

  it('writes quantities with a non-breaking space and singular forms', () => {
    expect(quantity(900, en)).toBe('15\u00a0min');
    expect(quantity(6 * 3600, en)).toBe('6\u00a0h');
    expect(quantity(6120, en)).toBe('1\u00a0h 42\u00a0min');
    expect(quantity(3 * 86400, tr)).toBe('3\u00a0g');
    expect(jobResult({ runningOperationId: null, lastRun: { id: 1, outcome: 'failed', trigger: 'scheduled', startedUtc: '', finishedUtc: null, durationMilliseconds: null, succeeded: 0, failed: 1, partial: 0, total: 1, failedUnits: [], reason: null } }, null, en).text).toBe('Failed: 1 of 1 database');
  });
});

describe('dirty tracking and save order', () => {
  it('treats a saved cron job as clean and notices a change', () => {
    const saved = job();
    const form = formOf(saved);
    expect(form.repeat).toBe('on-days');
    expect(isDraftDirty({ base: saved, form })).toBe(false);
    expect(isDraftDirty({ base: saved, form: { ...form, enabled: false } })).toBe(false);
    expect(isDraftDirty({ base: saved, form: { ...form, at: '04:00' } })).toBe(true);
    expect(isDraftDirty({ base: null, form })).toBe(true);
  });

  it('saves the window first, then the objective, then changed jobs, then new jobs', () => {
    const saved = job();
    const other = job({ id: 'log', name: 'Log', kind: 'log', version: 7 });
    const objective = objectiveFormOf(null);
    const steps = savePlan({
      drafts: [
        { key: 'new:1', base: null, form: newJobForm('differential', 'Diff', true) },
        { key: 'job:full', base: saved, form: { ...formOf(saved), name: 'Nightly full' } },
        { key: 'job:log', base: other, form: formOf(other) }
      ],
      window: { form: { days: ['monday'], from: '22:00', to: '06:00' }, base: null },
      objective: { form: { ...objective, loss: '15' }, base: objective }
    });
    expect(steps.map((step) => step.kind)).toEqual(['window', 'objective', 'update', 'create']);
    expect(steps[2]).toEqual({ kind: 'update', key: 'job:full' });
  });

  it('keeps the chosen cover while the kind allows it and falls back to the only cover otherwise', () => {
    const options = [
      { kind: 'full', supported: true, meaning: '', units: ['database', 'instance'] },
      { kind: 'log', supported: true, meaning: '', units: ['instance'] },
      { kind: 'differential', supported: false, meaning: '', units: [] }
    ] as JobKindOption[];
    expect(coversFor(options, 'full')).toEqual(['database', 'instance']);
    expect(coversFor(options, 'log')).toEqual(['instance']);
    expect(coversFor(options, 'differential')).toEqual(['database']);
    const full = { ...newJobForm('full', 'Full', false, coversFor(options, 'full')), cover: 'instance' as const };
    expect(newJobForm('full', 'Full', false, coversFor(options, 'full')).cover).toBe('database');
    expect(newJobForm('log', 'WAL', false, coversFor(options, 'log')).cover).toBe('instance');
    const log = withKind(full, 'log', false, false, coversFor(options, 'log'));
    expect(log.cover).toBe('instance');
    expect(withKind({ ...full, cover: 'database' }, 'log', false, false, coversFor(options, 'log')).cover).toBe('instance');
    expect(withKind(log, 'full', false, false, coversFor(options, 'full')).cover).toBe('instance');
    expect(toJobRequest(log).unit).toBe('instance');
  });

  it('sends clears for removed limits and keeps copy-only valid for the kind', () => {
    const form = withKind({ ...newJobForm('full', 'Full', true), copyOnly: true, alertAfter: null }, 'log', false, true);
    expect(form.copyOnly).toBe(false);
    expect(form.repeat).toBe('every-minutes');
    expect(form.scope).toBe('eligible');
    const request = toJobRequest({ ...form, alertAfter: null, stopAfter: 120 });
    expect(request.clearAlertAfter).toBe(true);
    expect(request.stopAfterMinutes).toBe(120);
    expect(request.schedule).toEqual({ repeat: 'every-minutes', days: expect.any(Array), at: '00:00', interval: 15 });
  });
});

describe('week geometry', () => {
  const from = '2026-11-29T21:00:00Z';
  const to = '2026-12-06T21:00:00Z';

  it('places bars by start and average duration and merges dense starts', () => {
    const daily = laneSegments({ starts: ['2026-11-30T00:00:00Z'], averageDurationSeconds: 6 * 3600 }, from, to);
    expect(daily).toEqual([{ left: 1.786, width: 3.571 }]);
    const unknown = laneSegments({ starts: ['2026-11-30T00:00:00Z'], averageDurationSeconds: null }, from, to);
    expect(unknown[0]?.width).toBe(0.25);
    const starts: string[] = [];
    for (let time = Date.parse(from); time < Date.parse(to); time += 15 * 60_000) {
      starts.push(new Date(time).toISOString());
    }
    expect(laneSegments({ starts, averageDurationSeconds: 12 }, from, to)).toEqual([{ left: 0, width: 100 }]);
    expect(rangeSegments([{ startUtc: '2026-11-29T19:00:00Z', endUtc: '2026-11-30T03:00:00Z' }], from, to)).toEqual([{ left: 0, width: 3.571 }]);
  });

  it('converts a local time of the schedule zone to UTC across daylight saving', () => {
    expect(zonedToUtc('2026-12-08', '06:00', 'Europe/Istanbul')?.toISOString()).toBe('2026-12-08T03:00:00.000Z');
    expect(zonedToUtc('2026-07-01', '06:00', 'Europe/Berlin')?.toISOString()).toBe('2026-07-01T04:00:00.000Z');
    expect(zonedToUtc('2026-12-01', '06:00', 'Europe/Berlin')?.toISOString()).toBe('2026-12-01T05:00:00.000Z');
    expect(zonedToUtc('2026-12-01', '25:00', 'Europe/Berlin')).toBeNull();
  });
});

describe('week sentences', () => {
  const week = (overrides: Partial<WeekPlan>): WeekPlan => ({
    fromUtc: '2026-11-29T21:00:00Z',
    toUtc: '2026-12-06T21:00:00Z',
    lanes: [],
    window: [],
    otherSources: [],
    fulls: [],
    sharedStaging: [],
    overlaps: [],
    ...overrides
  });

  it('states the margin, the shared staging and that they do not overlap', () => {
    const sentences = weekSentences(
      week({
        lanes: [{ sourceId: 'erp', sourceName: 'ERP', jobId: 'full', jobName: 'Nightly full', kind: 'full', starts: [], averageDurationSeconds: 6120, runsAveraged: 30, durationBasis: 'history' }],
        fulls: [{ jobId: 'full', jobName: 'Nightly full', typicalStart: '03:00', typicalEnd: '04:42', marginBeforeWindowClosesMinutes: 78, startsInsideWindow: true, endsInsideWindow: true }],
        sharedStaging: [{ sourceId: 'wh', sourceName: 'Warehouse', jobId: 'full', jobName: 'Full backup', typicalStart: '01:00', typicalEnd: '02:10' }]
      }),
      true,
      'Europe/Istanbul',
      en
    );
    expect(sentences.map((sentence) => sentence.template)).toEqual([
      'Nightly full ends around {end}, 1\u00a0h 18\u00a0min before the window closes.',
      'Warehouse uses the same staging volume from {start} to {end}; the two do not overlap.'
    ]);
    expect(sentences[0]?.values).toEqual({ end: '04:42' });
    expect(sentences.every((sentence) => sentence.tone === 'none')).toBe(true);
  });

  it('says what is not known yet instead of guessing', () => {
    const sentences = weekSentences(
      week({
        fulls: [{ jobId: 'full', jobName: 'Full backup', typicalStart: '03:00', typicalEnd: null, marginBeforeWindowClosesMinutes: null, startsInsideWindow: null, endsInsideWindow: null }],
        sharedStaging: [{ sourceId: 'wh', sourceName: 'Warehouse', jobId: 'full', jobName: 'Full backup', typicalStart: '01:00', typicalEnd: null }]
      }),
      false,
      'Europe/Istanbul',
      en
    );
    expect(sentences[0]?.template).toBe('Full backup starts at {start}; when it ends is not known yet, because it has not completed a run.');
    expect(sentences[1]?.template).toContain('is not known until it has completed a run');
  });

  it('warns when the full ends after the window closes or overlaps another source', () => {
    const sentences = weekSentences(
      week({
        lanes: [{ sourceId: 'erp', sourceName: 'ERP', jobId: 'full', jobName: 'Nightly full', kind: 'full', starts: [], averageDurationSeconds: 7200, runsAveraged: 3, durationBasis: 'history' }],
        fulls: [{ jobId: 'full', jobName: 'Nightly full', typicalStart: '05:00', typicalEnd: '07:00', marginBeforeWindowClosesMinutes: -60, startsInsideWindow: true, endsInsideWindow: false }],
        sharedStaging: [{ sourceId: 'wh', sourceName: 'Warehouse', jobId: 'full', jobName: 'Full backup', typicalStart: '05:30', typicalEnd: '06:10' }],
        overlaps: [{ jobId: 'full', jobName: 'Nightly full', otherSourceId: 'wh', otherSourceName: 'Warehouse', otherJobId: 'full', otherJobName: 'Full backup', startUtc: '2026-11-30T02:30:00Z', endUtc: '2026-11-30T03:10:00Z' }]
      }),
      true,
      'Europe/Istanbul',
      en
    );
    expect(sentences.map((sentence) => sentence.tone)).toEqual(['warn', 'warn']);
    expect(sentences[0]?.template).toContain('1\u00a0h after the window closes');
    expect(sentences[1]?.values.at).toBe('Mon 11-30 05:30');
  });

  it('tints a job whose last run took a full backup instead', () => {
    const last = { id: 2, outcome: 'succeeded' as const, trigger: 'manual' as const, startedUtc: '', finishedUtc: null, durationMilliseconds: 1, succeeded: 4, failed: 0, partial: 0, total: 4, failedUnits: [], reason: null };
    expect(rowTint({ lastRun: last, alert: null, runningOperationId: null })).toBe('none');
    expect(rowTint({ lastRun: { ...last, fullInstead: 1 }, alert: null, runningOperationId: null })).toBe('warn');
    expect(missedStartText({ code: 'job.start-too-late', message: 'x', scheduledUtc: '2026-12-04T01:48:00Z' }, 'Europe/Istanbul', en)).toBe('Missed the start at 12-04 04:48: the service was not running.');
    expect(missedStartText({ code: 'job.previous-run-running', message: 'x', scheduledUtc: '2026-12-04T01:48:00Z' }, 'UTC', en)).toBe('Skipped the start at 12-04 01:48: the previous run was still running.');
    expect(missedStartText({ code: 'job.other', message: 'Something else.', scheduledUtc: '2026-12-04T01:48:00Z' }, 'UTC', en)).toBe('The start at 12-04 01:48 was missed: Something else.');
    expect(rowTint({ lastRun: last, alert: null, missedStart: { code: 'job.start-too-late', message: 'x', fix: null, scheduledUtc: '2026-12-04T02:00:00Z' }, runningOperationId: null })).toBe('warn');
    expect(rowTint({ lastRun: { ...last, outcome: 'failed' }, alert: null, runningOperationId: null })).toBe('bad');
  });
});
