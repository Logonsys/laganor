import type { Heartbeat, HeartbeatSettings } from './api/types';
import type { FieldIssue } from './setup';

export interface HeartbeatKit {
  t: (key: string, values?: Record<string, string | number>) => string;
  plural: (key: string, count: number, values?: Record<string, string | number>) => string;
}

export interface HeartbeatForm {
  enabled: boolean;
  intervalMinutes: number;
  allowHttp: boolean;
  withholdOnAlarm: boolean;
  address: string;
}

export type HeartbeatTone = 'none' | 'warn' | 'bad';

export const heartbeatIntervals: readonly number[] = [1, 5, 10, 15, 30, 60];

export function heartbeatFormOf(settings: HeartbeatSettings): HeartbeatForm {
  return {
    enabled: settings.enabled ?? false,
    intervalMinutes: settings.intervalMinutes ?? 5,
    allowHttp: settings.allowHttp ?? false,
    withholdOnAlarm: settings.withholdOnAlarm ?? false,
    address: ''
  };
}

export function heartbeatSettingsOf(form: HeartbeatForm): HeartbeatSettings {
  return { enabled: form.enabled, intervalMinutes: form.intervalMinutes, allowHttp: form.allowHttp, withholdOnAlarm: form.withholdOnAlarm };
}

export function heartbeatIntervalChoices(current: number): number[] {
  return heartbeatIntervals.includes(current) ? [...heartbeatIntervals] : [...heartbeatIntervals, current].sort((a, b) => a - b);
}

export function heartbeatIntervalText(minutes: number, kit: HeartbeatKit): string {
  return minutes % 60 === 0 ? kit.plural('heartbeat.interval.hours', minutes / 60) : kit.plural('heartbeat.interval.minutes', minutes);
}

export function heartbeatFormIssues(form: HeartbeatForm, addressStored: boolean, kit: HeartbeatKit): FieldIssue[] {
  const address = form.address.trim();
  if (address === '') {
    return form.enabled && !addressStored ? [{ field: 'address', text: kit.t('heartbeat.issue.addressRequired') }] : [];
  }
  const lower = address.toLowerCase();
  const secure = lower.startsWith(['https:', '', ''].join('/'));
  const plain = lower.startsWith(['http:', '', ''].join('/'));
  if (!secure && !plain) {
    return [{ field: 'address', text: kit.t('heartbeat.issue.addressInvalid') }];
  }
  return plain && !form.allowHttp ? [{ field: 'address', text: kit.t('heartbeat.issue.addressInsecure') }] : [];
}

export function heartbeatDirty(form: HeartbeatForm, saved: HeartbeatSettings): boolean {
  return form.address.trim() !== '' || JSON.stringify(heartbeatSettingsOf(form)) !== JSON.stringify(heartbeatSettingsOf(heartbeatFormOf(saved)));
}

export function heartbeatState(status: Heartbeat, kit: HeartbeatKit): { text: string; tone: HeartbeatTone } {
  switch (status.state) {
    case 'disabled':
      return { text: kit.t('heartbeat.state.disabled'), tone: 'none' };
    case 'not-configured':
      return { text: kit.t('heartbeat.state.notConfigured'), tone: 'warn' };
    case 'not-sent-yet':
      return { text: kit.t('heartbeat.state.notSentYet'), tone: 'none' };
    case 'sent':
      return { text: kit.t('heartbeat.state.sent'), tone: 'none' };
    case 'withheld':
      return { text: kit.plural('heartbeat.state.withheld', status.openAlarms ?? 0), tone: 'warn' };
    case 'failed':
      return { text: kit.t('heartbeat.state.failed', { reason: status.message ?? status.errorCode ?? '' }), tone: 'bad' };
    default:
      return { text: status.state, tone: 'none' };
  }
}
