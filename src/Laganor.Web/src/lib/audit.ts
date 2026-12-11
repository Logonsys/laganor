import type { AuditRecord } from './api/types';
import { formatUtc } from './format';
import { parseUtcInput } from './restore';

export type AuditOutcomeChoice = 'all' | 'success' | 'failure' | 'denied';

export interface AuditFilters {
  from: string;
  to: string;
  actor: string;
  area: string;
  outcome: AuditOutcomeChoice;
  targetId: string;
}

export const emptyFilters: AuditFilters = { from: '', to: '', actor: '', area: '', outcome: 'all', targetId: '' };

export const auditAreas: readonly string[] = [
  'auth.',
  'user.',
  'token.',
  'setup.',
  'source.',
  'storage-target.',
  'notification-channel.',
  'secret-source.',
  'heartbeat.',
  'job.',
  'run.',
  'restore.',
  'operation.',
  'key.',
  'catalog.',
  'settings.',
  'sso.',
  'configuration.',
  'support-bundle.',
  'server.'
];

const datePattern = /^\d{4}-\d{2}-\d{2}$/;

export function parseBound(text: string, endOfDay: boolean): Date | null | 'invalid' {
  const trimmed = text.trim();
  if (trimmed === '') {
    return null;
  }
  if (datePattern.test(trimmed)) {
    const start = parseUtcInput(`${trimmed} 00:00:00`);
    if (start === null) {
      return 'invalid';
    }
    return endOfDay ? new Date(start.getTime() + 24 * 60 * 60 * 1000) : start;
  }
  return parseUtcInput(trimmed) ?? 'invalid';
}

export type FilterProblem = 'from' | 'to' | 'range';

export function filterProblems(filters: AuditFilters): FilterProblem[] {
  const from = parseBound(filters.from, false);
  const to = parseBound(filters.to, true);
  const problems: FilterProblem[] = [];
  if (from === 'invalid') {
    problems.push('from');
  }
  if (to === 'invalid') {
    problems.push('to');
  }
  if (from instanceof Date && to instanceof Date && from.getTime() >= to.getTime()) {
    problems.push('range');
  }
  return problems;
}

export function auditQuery(filters: AuditFilters): Record<string, string> {
  const query: Record<string, string> = {};
  const from = parseBound(filters.from, false);
  const to = parseBound(filters.to, true);
  if (from instanceof Date) {
    query.from = from.toISOString();
  }
  if (to instanceof Date) {
    query.to = to.toISOString();
  }
  if (filters.actor.trim() !== '') {
    query.actor = filters.actor.trim();
  }
  if (filters.area !== '') {
    query.action = filters.area;
  }
  if (filters.outcome !== 'all') {
    query.outcome = filters.outcome;
  }
  if (filters.targetId.trim() !== '') {
    query.targetId = filters.targetId.trim();
  }
  return query;
}

export function isFiltered(filters: AuditFilters): boolean {
  return Object.keys(auditQuery(filters)).length > 0;
}

export function targetText(record: AuditRecord, userNames: ReadonlyMap<string, string> = new Map()): string {
  if (record.targetType == null) {
    return '';
  }
  if (record.targetId == null) {
    return record.targetType;
  }
  const name = record.targetType === 'user' ? userNames.get(record.targetId) : undefined;
  return `${record.targetType} ${name ?? record.targetId}`;
}

export function detailText(detail: unknown): string {
  return detail == null ? '' : JSON.stringify(detail, null, 2);
}

function csvCell(value: string): string {
  const guarded = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
  return /[",\r\n]/.test(guarded) ? `"${guarded.replaceAll('"', '""')}"` : guarded;
}

export const csvHeader: readonly string[] = ['sequence', 'occurredUtc', 'actor', 'sourceAddress', 'action', 'targetType', 'targetId', 'outcome', 'detail'];

export function toCsv(records: readonly AuditRecord[]): string {
  const lines = [csvHeader.join(',')];
  for (const record of records) {
    lines.push(
      [
        String(record.sequence),
        formatUtc(record.occurredUtc),
        record.actorName ?? '',
        record.sourceAddress ?? '',
        record.action,
        record.targetType ?? '',
        record.targetId ?? '',
        record.outcome,
        record.detail == null ? '' : JSON.stringify(record.detail)
      ]
        .map(csvCell)
        .join(',')
    );
  }
  return lines.join('\r\n') + '\r\n';
}
