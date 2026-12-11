import type { DayOfWeek, DrillItem, DrillNotify, DrillPlan, DrillPlanRequest, DrillReport, DrillSelection, ScheduleRepeat } from './api/types';
import { formatUtc } from './format';
import { scheduleRequest } from './jobs';

export const drillSelections: readonly DrillSelection[] = ['one-at-a-time', 'all', 'chosen'];
export const drillNotifies: readonly DrillNotify[] = ['failures', 'always'];
export const drillHours: readonly number[] = [1, 2, 3, 4, 6, 8, 12, 24];

export interface DrillForm {
  enabled: boolean;
  repeat: ScheduleRepeat;
  days: DayOfWeek[];
  at: string;
  interval: string;
  cron: string;
  selection: DrillSelection;
  databases: string[];
  target: string;
  check: boolean;
  maxHours: number;
  notify: DrillNotify;
}

export function drillFormOf(plan: DrillPlan): DrillForm {
  return {
    enabled: plan.enabled,
    repeat: plan.schedule.repeat ?? 'on-days',
    days: [...plan.schedule.days],
    at: plan.schedule.at,
    interval: String(plan.schedule.interval),
    cron: plan.schedule.cron ?? '',
    selection: plan.selection,
    databases: [...plan.databases],
    target: plan.targetSourceId,
    check: plan.check,
    maxHours: plan.maxHours,
    notify: plan.notify
  };
}

export function drillRequestOf(form: DrillForm): DrillPlanRequest {
  return {
    enabled: form.enabled,
    schedule: scheduleRequest(form),
    selection: form.selection,
    databases: form.selection === 'chosen' ? [...form.databases] : [],
    targetSourceId: form.target,
    check: form.check,
    maxHours: form.maxHours,
    notify: form.notify
  };
}

export function isDrillDirty(form: DrillForm, plan: DrillPlan): boolean {
  return JSON.stringify(drillRequestOf(form)) !== JSON.stringify(drillRequestOf(drillFormOf(plan)));
}

export function hoursChoices(current: number): number[] {
  return drillHours.includes(current) ? [...drillHours] : [...drillHours, current].sort((a, b) => a - b);
}

export function pointAgeSeconds(item: Pick<DrillItem, 'pointAgeSeconds'>): number | null {
  return item.pointAgeSeconds == null ? null : item.pointAgeSeconds;
}

function csvCell(value: string): string {
  const guarded = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
  return /[",\r\n]/.test(guarded) ? `"${guarded.replaceAll('"', '""')}"` : guarded;
}

export const drillCsvHeader: readonly string[] = [
  'drillRunId',
  'startedUtc',
  'trigger',
  'startedBy',
  'targetSource',
  'database',
  'drillDatabase',
  'outcome',
  'errorCode',
  'restoredPointUtc',
  'pointAgeSeconds',
  'downloadMs',
  'restoreMs',
  'checkMs',
  'totalMs',
  'downloadBytes',
  'check',
  'checkErrors',
  'condition',
  'backups'
];

function number(value: number | null | undefined): string {
  return value == null ? '' : String(value);
}

export function drillCsv(report: DrillReport): string {
  const run = report.run;
  const lines = [drillCsvHeader.join(',')];
  for (const item of report.items) {
    lines.push(
      [
        String(run.id),
        formatUtc(run.startedUtc),
        run.trigger,
        run.startedBy,
        run.targetSourceName,
        item.database,
        item.drillDatabase ?? '',
        item.outcome,
        item.error?.code ?? '',
        item.restoredPointUtc == null ? '' : formatUtc(item.restoredPointUtc),
        number(item.pointAgeSeconds),
        number(item.downloadMs),
        number(item.restoreMs),
        number(item.checkMs),
        number(item.totalMs),
        number(item.downloadBytes),
        item.checkOutcome ?? '',
        number(item.checkErrors),
        item.condition ?? '',
        item.steps.map((step) => `${step.kind}:${step.artifactId}@${step.targetId}`).join(' ')
      ]
        .map(csvCell)
        .join(',')
    );
  }
  return lines.join('\r\n') + '\r\n';
}

export function drillCsvName(report: DrillReport): string {
  return `laganor-drill-${report.run.sourceId}-${report.run.id}.csv`;
}
