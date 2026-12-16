import type { ExternalSecretReferenceRequest, NotificationChannel, NotificationChannelRequest, NotificationField, NotificationKind, NotificationOptions } from './api/types';
import { choiceOf, referenceRequest, type SecretChoice } from './secretSources';
import type { FieldIssue } from './setup';
import type { Tone } from './tone';

export type ChannelScope = 'all' | 'chosen';

export interface ChannelForm {
  id: string | null;
  kind: string;
  name: string;
  language: string;
  events: string[];
  scope: ChannelScope;
  sourceIds: string[];
  values: Record<string, string>;
  flags: Record<string, boolean>;
  choices: Record<string, SecretChoice>;
}

export interface NotifyKit {
  t: (key: string, params?: Record<string, string | number>) => string;
  plural: (key: string, count: number, params?: Record<string, string | number>) => string;
}

export type ChannelStateName = 'off' | 'none' | 'delivered' | 'failed';

export const restoreEvents: readonly string[] = ['restore.failed', 'restore.completed-with-errors', 'restore.succeeded'];

export function eventGroup(event: string): 'backup' | 'restore' {
  return event.startsWith('restore.') ? 'restore' : 'backup';
}

export function fieldVisible(field: Pick<NotificationField, 'visibleWhen'>, values: Readonly<Record<string, string>>): boolean {
  const rule = field.visibleWhen ?? null;
  const cut = rule === null ? -1 : rule.indexOf('=');
  if (rule === null || cut <= 0) {
    return true;
  }
  return rule
    .slice(cut + 1)
    .split('|')
    .includes(values[rule.slice(0, cut)] ?? '');
}

export function newChannelForm(kind: NotificationKind, options: NotificationOptions, language: string): ChannelForm {
  const values: Record<string, string> = {};
  const flags: Record<string, boolean> = {};
  for (const field of kind.fields) {
    if (field.kind === 'switch') {
      flags[field.name] = field.default === 'true';
    } else {
      values[field.name] = field.secret ? '' : (field.default ?? '');
    }
  }
  return {
    id: null,
    kind: kind.kind,
    name: '',
    language: options.languages.includes(language) ? language : (options.languages[0] ?? 'en'),
    events: [...options.defaultEvents],
    scope: 'all',
    sourceIds: [],
    values,
    flags,
    choices: {}
  };
}

function settingText(value: unknown): string {
  if (Array.isArray(value)) {
    return value.filter((item): item is string => typeof item === 'string').join('\n');
  }
  return typeof value === 'string' || typeof value === 'number' ? String(value) : '';
}

export function channelFormOf(channel: NotificationChannel, kind: NotificationKind): ChannelForm {
  const settings = channel.settings as Record<string, unknown>;
  const values: Record<string, string> = {};
  const flags: Record<string, boolean> = {};
  for (const field of kind.fields) {
    if (field.kind === 'switch') {
      flags[field.name] = settings[field.name] === true;
    } else if (field.kind === 'choice') {
      values[field.name] = settingText(settings[field.name]) || (field.choices[0] ?? '');
    } else {
      values[field.name] = field.secret ? '' : settingText(settings[field.name]);
    }
  }
  return {
    id: channel.id,
    kind: channel.kind,
    name: channel.name,
    language: channel.language,
    events: [...channel.events],
    scope: channel.sourceIds == null ? 'all' : 'chosen',
    sourceIds: [...(channel.sourceIds ?? [])],
    values,
    flags,
    choices: Object.fromEntries(channel.secrets.map((secret) => [secret.name, choiceOf(secret.reference)]))
  };
}

export function listItems(text: string): string[] {
  return text
    .split(/[\n,;]/)
    .map((item) => item.trim())
    .filter((item) => item !== '');
}

export function channelRequestOf(form: ChannelForm, kind: NotificationKind, eventOrder: readonly string[]): NotificationChannelRequest {
  const settings: Record<string, unknown> = {};
  const secrets: Record<string, string> = {};
  const references: Record<string, ExternalSecretReferenceRequest> = {};
  for (const field of kind.fields) {
    if (!fieldVisible(field, form.values)) {
      continue;
    }
    const text = (form.values[field.name] ?? '').trim();
    if (field.secret) {
      const reference = referenceRequest(form.choices[field.name] ?? choiceOf(null));
      if (reference !== null) {
        references[field.name] = reference;
      } else if (text !== '') {
        secrets[field.name] = text;
      }
    } else if (field.kind === 'switch') {
      settings[field.name] = form.flags[field.name] === true;
    } else if (field.kind === 'list') {
      const items = listItems(text);
      if (items.length > 0) {
        settings[field.name] = items;
      }
    } else if (field.kind === 'number') {
      if (text !== '') {
        settings[field.name] = /^[0-9]+$/.test(text) ? Number(text) : text;
      }
    } else if (text !== '') {
      settings[field.name] = text;
    }
  }
  return {
    name: form.name.trim(),
    kind: form.id === null ? form.kind : null,
    language: form.language,
    events: eventOrder.filter((event) => form.events.includes(event)),
    sourceIds: form.scope === 'all' ? [] : [...form.sourceIds],
    settings: settings as NotificationChannelRequest['settings'],
    secrets,
    ...(Object.keys(references).length > 0 ? { secretReferences: references } : {})
  };
}

export function fieldKey(field: NotificationField): string {
  return `${field.secret ? 'secrets' : 'settings'}.${field.name}`;
}

export function channelFormIssues(form: ChannelForm, kind: NotificationKind, storedSecrets: readonly string[], kit: Pick<NotifyKit, 't'>, referenced: readonly string[] = []): FieldIssue[] {
  const issues: FieldIssue[] = [];
  if (form.name.trim() === '') {
    issues.push({ field: 'name', text: kit.t('notify.form.nameRequired') });
  }
  for (const field of kind.fields) {
    if (!fieldVisible(field, form.values)) {
      continue;
    }
    const choice = form.choices[field.name] ?? choiceOf(null);
    if (field.secret && choice.mode === 'external') {
      if (choice.sourceId === '') {
        issues.push({ field: `secretReferences.${field.name}.sourceId`, text: kit.t('secretChoice.sourceRequired') });
      } else if (choice.path.trim() === '') {
        issues.push({ field: `secretReferences.${field.name}.path`, text: kit.t('secretChoice.pathRequired') });
      }
      continue;
    }
    if (field.secret && referenced.includes(field.name) && (form.values[field.name] ?? '').trim() === '') {
      issues.push({ field: `secretReferences.${field.name}`, text: kit.t('secretChoice.enterValue') });
      continue;
    }
    if (!field.required || field.kind === 'switch') {
      continue;
    }
    const empty = (form.values[field.name] ?? '').trim() === '';
    if (empty && !(field.secret && storedSecrets.includes(field.name))) {
      issues.push({ field: fieldKey(field), text: kit.t('notify.form.required') });
    }
  }
  if (form.events.length === 0) {
    issues.push({ field: 'events', text: kit.t('notify.form.eventsRequired') });
  }
  if (form.scope === 'chosen' && form.sourceIds.length === 0) {
    issues.push({ field: 'sourceIds', text: kit.t('notify.form.sourcesRequired') });
  }
  return issues;
}

function sameSet(left: readonly string[], right: readonly string[]): boolean {
  return left.length === right.length && left.every((item) => right.includes(item));
}

export function eventsSummary(events: readonly string[], options: Pick<NotificationOptions, 'events' | 'defaultEvents'>, kit: NotifyKit): string {
  if (sameSet(events, options.events)) {
    return kit.t('notify.events.all');
  }
  if (sameSet(events, options.defaultEvents)) {
    return kit.t('notify.events.problems');
  }
  if (events.length === 1) {
    return kit.t(`notify.event.${events[0]}`);
  }
  return kit.t('notify.events.some', { count: events.length, total: options.events.length });
}

export function scopeSummary(channel: Pick<NotificationChannel, 'sourceIds'>, names: ReadonlyMap<string, string>, kit: NotifyKit): string {
  const ids = channel.sourceIds;
  if (ids == null) {
    return kit.t('notify.scope.all');
  }
  if (ids.length <= 2) {
    return ids.map((id) => names.get(id) ?? id).join(', ');
  }
  return kit.plural('notify.scope.count', ids.length);
}

export function channelState(channel: Pick<NotificationChannel, 'enabled' | 'lastDelivery'>): ChannelStateName {
  if (!channel.enabled) {
    return 'off';
  }
  if (channel.lastDelivery == null) {
    return 'none';
  }
  return channel.lastDelivery.outcome === 'delivered' ? 'delivered' : 'failed';
}

export function channelTone(state: ChannelStateName): Tone {
  return state === 'failed' ? 'bad' : 'none';
}

export function channelsTone(channels: readonly Pick<NotificationChannel, 'enabled' | 'lastDelivery'>[]): Tone {
  return channels.some((channel) => channelState(channel) === 'failed') ? 'warn' : 'none';
}

export function restoreRecipients(channels: readonly NotificationChannel[], sourceId: string): NotificationChannel[] {
  return channels.filter(
    (channel) => channel.enabled && channel.events.some((event) => restoreEvents.includes(event)) && (channel.sourceIds == null || channel.sourceIds.includes(sourceId))
  );
}

export function deliveryReason(delivery: { errorMessage?: string | null; errorCode?: string | null; detail?: string | null }): string {
  const text = delivery.errorMessage ?? delivery.errorCode ?? '';
  return delivery.detail == null || delivery.detail === '' ? text : text === '' ? delivery.detail : `${text} (${delivery.detail})`;
}
