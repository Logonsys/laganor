import type { DayOfWeek } from './api/types';
import { retentionProblem, tierKeys, type RetentionFields, type TierKey } from './retention';

const dayMs = 24 * 60 * 60 * 1000;

export interface PreviewRow {
  key: TierKey;
  count: number;
  first: Date;
  last: Date;
}

export interface TierPreview {
  rows: PreviewRow[];
  total: number;
  oldest: Date;
}

export interface DaysPreview {
  count: number;
  first: Date;
  last: Date;
}

export function calendarToday(zone?: string, now: Date = new Date()): Date {
  const parts = new Intl.DateTimeFormat('en-CA', { timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(now);
  const part = (type: string): number => Number(parts.find((item) => item.type === type)?.value);
  return new Date(Date.UTC(part('year'), part('month') - 1, part('day')));
}

function count(fields: RetentionFields, key: keyof RetentionFields): number {
  const text = String(fields[key]).trim();
  return /^\d{1,6}$/.test(text) ? Number(text) : 0;
}

function addDays(date: Date, days: number): Date {
  return new Date(date.getTime() + days * dayMs);
}

function addMonths(date: Date, months: number): Date {
  return new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth() + months, 1));
}

const dayNumbers: Record<DayOfWeek, number> = { sunday: 0, monday: 1, tuesday: 2, wednesday: 3, thursday: 4, friday: 5, saturday: 6 };

type Runs = (date: Date) => boolean;

function firstRun(from: Date, to: Date, runs: Runs): Date | null {
  for (let date = from; date.getTime() <= to.getTime(); date = addDays(date, 1)) {
    if (runs(date)) {
      return date;
    }
  }
  return null;
}

function earlier(a: Date, b: Date): Date {
  return a.getTime() <= b.getTime() ? a : b;
}

function datesOf(key: TierKey, n: number, today: Date, runs: Runs): Date[] {
  const year = today.getUTCFullYear();
  const starts = (start: Date, end: (start: Date) => Date): Date | null => firstRun(start, earlier(end(start), today), runs);
  switch (key) {
    case 'keepDaily':
      return Array.from({ length: n }, (_, i) => addDays(today, -i)).filter(runs);
    case 'keepWeekly': {
      const monday = addDays(today, -((today.getUTCDay() + 6) % 7));
      return Array.from({ length: n }, (_, i) => starts(addDays(monday, -7 * i), (start) => addDays(start, 6))).filter((date) => date !== null);
    }
    case 'keepMonthly': {
      const first = new Date(Date.UTC(year, today.getUTCMonth(), 1));
      return Array.from({ length: n }, (_, i) => starts(addMonths(first, -i), (start) => addDays(addMonths(start, 1), -1))).filter((date) => date !== null);
    }
    case 'keepYearly':
      return Array.from({ length: n }, (_, i) => starts(new Date(Date.UTC(year - i, 0, 1)), (start) => new Date(Date.UTC(start.getUTCFullYear(), 11, 31)))).filter((date) => date !== null);
  }
}

export function keptOfDay(fields: RetentionFields, perDay: number): number {
  return Math.max(1, Math.min(perDay, count(fields, 'keepPerDay') || 1));
}

export function tierPreview(fields: RetentionFields, today: Date, runsOn?: readonly DayOfWeek[], perDay = 1): TierPreview | null {
  if (fields.retentionMode !== 'tiers' || retentionProblem(fields) !== null) {
    return null;
  }
  const days = runsOn === undefined ? null : new Set(runsOn.map((day) => dayNumbers[day]));
  const runs: Runs = (date) => days === null || days.has(date.getUTCDay());
  const kept = new Set<string>();
  const rows: PreviewRow[] = [];
  for (const key of tierKeys) {
    const dates = datesOf(key, Math.min(count(fields, key), 3650), today, runs);
    if (dates.length === 0) {
      continue;
    }
    const runsOfDay = key === 'keepDaily' ? Array.from({ length: keptOfDay(fields, perDay) }, (_, run) => perDay - 1 - run) : [0];
    dates.forEach((date) => runsOfDay.forEach((run) => kept.add(`${date.getTime()}:${run}`)));
    rows.push({ key, count: dates.length * runsOfDay.length, first: dates[dates.length - 1]!, last: dates[0]! });
  }
  const oldest = Math.min(...rows.map((row) => row.first.getTime()));
  return rows.length === 0 ? null : { rows, total: kept.size, oldest: new Date(oldest) };
}

export function daysPreview(fields: RetentionFields, today: Date): DaysPreview | null {
  if (fields.retentionMode !== 'days' || retentionProblem(fields) !== null) {
    return null;
  }
  const days = count(fields, 'keepDays');
  return { count: days, first: addDays(today, -(days - 1)), last: today };
}

export interface PreviewSchedule {
  perDay: number | null;
  days: readonly DayOfWeek[];
  times?: readonly string[] | null;
}

export function keptByDays(days: number, schedule: PreviewSchedule): number {
  return Math.round((days * (schedule.perDay ?? 1) * schedule.days.length) / 7);
}
