import type { AuditRecord, KeyDetail, KeySummary, User } from './api/types';
import { formatUtcDay } from './format';
import type { Tone } from './tone';

export interface Kit {
  t: (key: string, params?: Record<string, string | number>) => string;
  plural: (key: string, count: number, params?: Record<string, string | number>) => string;
}

export interface Sentence {
  text: string;
  tone: Tone;
}

export function shortKeyId(id: string): string {
  return id.split('-').slice(0, 4).join('-');
}

export function tinyKeyId(id: string): string {
  return id.split('-').slice(0, 2).join('-');
}

export function selectedKey(keys: readonly KeyDetail[], requested: string | null): KeyDetail | null {
  return keys.find((key) => key.id === requested) ?? keys.find((key) => key.state === 'active') ?? keys[0] ?? null;
}

export function needsEscrow(key: KeyDetail): boolean {
  return key.state === 'active' || key.liveBackups > 0;
}

export function escrowSentence(key: KeyDetail, kit: Kit): Sentence {
  const escrow = key.escrow;
  const tone: Tone = needsEscrow(key) && escrow.standing !== 'confirmed' ? 'warn' : 'none';
  if (escrow.confirmedUtc != null) {
    const confirmed = { time: formatUtcDay(escrow.confirmedUtc), who: escrow.confirmedBy ?? '' };
    if (escrow.standing === 'confirmation-due') {
      return { text: kit.t('keys.escrow.due', { ...confirmed, due: formatUtcDay(escrow.confirmationDueUtc) }), tone };
    }
    return { text: kit.t('keys.escrow.confirmed', confirmed), tone };
  }
  if (escrow.exportedUtc != null) {
    return { text: kit.t('keys.escrow.exported', { time: formatUtcDay(escrow.exportedUtc) }), tone };
  }
  return { text: kit.t('keys.escrow.none'), tone };
}

export function neededSentence(key: KeyDetail, kit: Kit): string {
  const needed = key.needed;
  switch (needed.state) {
    case 'in-use':
      return kit.t('keys.needed.inUse');
    case 'until':
      return kit.t('keys.needed.until', { date: formatUtcDay(needed.untilUtc) });
    case 'open-ended':
      return kit.t('keys.needed.openEnded', { database: needed.database ?? '', source: needed.sourceName ?? '' });
    case 'copies-unsettled':
      return kit.t('keys.needed.unsettled');
    case 'expired':
      return kit.t('keys.needed.expired');
    default:
      return kit.t('keys.needed.notNeeded');
  }
}

export function inUseText(key: KeyDetail, kit: Kit): string {
  const since = formatUtcDay(key.activatedUtc ?? key.createdUtc);
  if (key.state === 'active') {
    return kit.t('keys.inUse.active', { since });
  }
  if (key.activatedUtc == null && key.createdHow === 'import') {
    return kit.t('keys.inUse.importedRetired');
  }
  if (key.retiredUtc != null) {
    return kit.t('keys.inUse.range', { since, until: formatUtcDay(key.retiredUtc) });
  }
  return kit.t('keys.inUse.retiredUnknown', { since });
}

export function headerState(summary: KeySummary): { key: string; tone: Tone } {
  const active = summary.keys.find((key) => key.state === 'active');
  if (active === undefined) {
    return { key: 'keys.state.noActive', tone: 'bad' };
  }
  const open = summary.keys.filter(needsEscrow).map((key) => key.escrow.standing);
  if (open.includes('not-confirmed')) {
    return { key: 'keys.state.unconfirmed', tone: 'warn' };
  }
  if (open.includes('confirmation-due')) {
    return { key: 'keys.state.due', tone: 'warn' };
  }
  return { key: 'keys.state.confirmed', tone: 'calm' };
}

export function copiesElsewhere(summary: KeySummary, kit: Kit): Sentence[] {
  const sentences: Sentence[] = [];
  for (const key of summary.keys.filter(needsEscrow)) {
    const name = tinyKeyId(key.id);
    const escrow = key.escrow;
    if (escrow.confirmedUtc != null) {
      sentences.push({
        text: kit.t(escrow.standing === 'confirmation-due' ? 'keys.lost.copyDue' : 'keys.lost.copyConfirmed', {
          key: name,
          time: formatUtcDay(escrow.confirmedUtc),
          who: escrow.confirmedBy ?? ''
        }),
        tone: escrow.standing === 'confirmation-due' ? 'warn' : 'none'
      });
    } else if (escrow.exportedUtc != null) {
      sentences.push({ text: kit.t('keys.lost.copyExported', { key: name, time: formatUtcDay(escrow.exportedUtc) }), tone: 'warn' });
    } else {
      sentences.push({ text: kit.t('keys.lost.copyNone', { key: name }), tone: 'warn' });
    }
  }
  if (sentences.length === 0) {
    sentences.push({ text: kit.t('keys.lost.noKeys'), tone: 'none' });
  }
  return sentences;
}

export function deleteReason(key: KeyDetail, kit: Kit): string | null {
  if (key.deletable) {
    return null;
  }
  return key.state === 'active' ? kit.t('keys.delete.active') : kit.plural('keys.delete.needed', key.liveBackups);
}

function detailOf(record: AuditRecord): Record<string, unknown> {
  return record.detail !== null && record.detail !== undefined && typeof record.detail === 'object' && !Array.isArray(record.detail) ? (record.detail as Record<string, unknown>) : {};
}

function textOf(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

export function eventKeyId(record: AuditRecord): string {
  const detail = detailOf(record);
  return textOf(detail['keyId']) || (record.targetId ?? '');
}

const verbs: Record<string, string> = {
  'key.created': 'created',
  'key.rotated': 'rotated',
  'key.imported': 'imported',
  'key.escrow-exported': 'exported',
  'key.escrow-confirmed': 'confirmed',
  'key.deleted': 'deleted'
};

export function eventText(record: AuditRecord, kit: Kit): string {
  const verb = verbs[record.action] ?? 'other';
  const detail = detailOf(record);
  if (record.outcome === 'denied') {
    return kit.t(textOf(detail['reason']) === 'token' ? 'keys.events.deniedToken' : 'keys.events.denied', { action: kit.t(`keys.events.try.${verb}`) });
  }
  if (record.outcome === 'failure') {
    return kit.t('keys.events.failed', { action: kit.t(`keys.events.try.${verb}`), code: textOf(detail['error']) });
  }
  switch (verb) {
    case 'rotated': {
      const previous = textOf(detail['previousKeyId']);
      const params = { previous: tinyKeyId(previous), next: tinyKeyId(eventKeyId(record)) };
      if (previous === '') {
        return kit.t(detail['scheduled'] === true ? 'keys.events.rotatedScheduledNoPrevious' : 'keys.events.rotatedNoPrevious', params);
      }
      return kit.t(detail['scheduled'] === true ? 'keys.events.rotatedScheduled' : 'keys.events.rotated', params);
    }
    case 'imported':
      return kit.t(textOf(detail['state']) === 'active' ? 'keys.events.importedActive' : 'keys.events.importedRetired');
    case 'other':
      return record.action;
    default:
      return kit.t(`keys.events.${verb}`);
  }
}

export function actorText(record: AuditRecord, users: readonly User[] | null, kit: Kit): string {
  if (record.actorId == null) {
    return record.actorName === 'system' ? kit.t('keys.events.system') : record.actorName;
  }
  const user = users?.find((candidate) => candidate.id === record.actorId);
  return user === undefined ? record.actorName : kit.t('keys.events.actor', { name: record.actorName, role: kit.t(`role.${user.role}`) });
}

export function ageInDays(createdUtc: string, now: Date): number {
  return Math.max(0, Math.floor((now.getTime() - new Date(createdUtc).getTime()) / 86400000));
}

export const rotationChoices: readonly number[] = [3, 6, 12, 24];
export const reconfirmChoices: readonly number[] = [3, 6, 12];

export function withCurrent(choices: readonly number[], current: number): number[] {
  return choices.includes(current) ? [...choices] : [...choices, current].sort((a, b) => a - b);
}
