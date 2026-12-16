import type { Overview, OverviewStatistics, OverviewWarning } from './api/types';

export type HostTab = 'summary' | 'protection' | 'runs' | 'storage' | 'readiness' | 'security' | 'system';

export const hostTabs: readonly HostTab[] = ['summary', 'protection', 'runs', 'storage', 'readiness', 'security', 'system'];

const jobCodes: readonly string[] = ['overview.job-no-recent-success', 'overview.job-start-missed'];
const behindCodes: readonly string[] = ['overview.source-never-succeeded', 'overview.last-run-failed', ...jobCodes];

export function sourceOfWarning(warning: Pick<OverviewWarning, 'code' | 'subject'>): string | null {
  if (!behindCodes.includes(warning.code) || warning.subject == null || warning.subject === '') {
    return null;
  }
  return jobCodes.includes(warning.code) ? (warning.subject.split('/')[0] ?? null) : warning.subject;
}

export interface WithinTarget {
  total: number;
  within: number;
  behind: string[];
}

export function withinTarget(overview: Pick<Overview, 'sources' | 'warnings'>): WithinTarget {
  const enabled = overview.sources.filter((source) => source.enabled);
  const behind = new Set(overview.warnings.map(sourceOfWarning).filter((id): id is string => id !== null));
  const names = enabled.filter((source) => behind.has(source.id)).map((source) => source.name);
  return { total: enabled.length, within: enabled.length - names.length, behind: names };
}

export function percent(part: number, whole: number): number | null {
  return whole <= 0 ? null : Math.round((part / whole) * 1000) / 10;
}

export interface DayBar {
  day: string;
  runs: number;
  failed: number;
  height: number;
  failedHeight: number;
}

export function dayBars(days: OverviewStatistics['days']): DayBar[] {
  const most = Math.max(1, ...days.map((day) => day.runs));
  return days.map((day) => ({
    day: day.day,
    runs: day.runs,
    failed: day.failed,
    height: Math.round((day.runs / most) * 100),
    failedHeight: Math.round((day.failed / most) * 100)
  }));
}

export function sourceRate(statistics: Pick<OverviewStatistics, 'sources'>, sourceId: string): { runs: number; succeeded: number } | null {
  const row = statistics.sources.find((source) => source.sourceId === sourceId);
  return row === undefined ? null : { runs: row.runs, succeeded: row.succeeded };
}

export function daysUntil(value: string | null | undefined, now: Date): number | null {
  if (value == null) {
    return null;
  }
  const time = new Date(value).getTime();
  return Number.isNaN(time) ? null : Math.floor((time - now.getTime()) / 86_400_000);
}

export interface FirstStep {
  key: 'target' | 'source' | 'job';
  done: boolean;
}

export interface FirstSteps {
  steps: FirstStep[];
  sourceWithoutJob: { id: string; name: string } | null;
}

export function firstSteps(targetCount: number, sources: readonly { id: string; name: string; jobCount?: number }[]): FirstSteps {
  const withoutJob = sources.find((source) => (source.jobCount ?? 0) === 0) ?? null;
  return {
    steps: [
      { key: 'target', done: targetCount > 0 },
      { key: 'source', done: sources.length > 0 },
      { key: 'job', done: sources.some((source) => (source.jobCount ?? 0) > 0) }
    ],
    sourceWithoutJob: withoutJob === null ? null : { id: withoutJob.id, name: withoutJob.name }
  };
}
