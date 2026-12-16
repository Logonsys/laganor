import { describe, expect, it } from 'vitest';
import type { NotificationChannel, NotificationKind, NotificationOptions } from './api/types';
import {
  channelFormIssues,
  channelFormOf,
  channelRequestOf,
  channelState,
  channelsTone,
  deliveryReason,
  eventsSummary,
  fieldVisible,
  listItems,
  newChannelForm,
  restoreRecipients,
  scopeSummary
} from './notifications';

const email: NotificationKind = {
  kind: 'email',
  fields: [
    { name: 'host', kind: 'text', required: true, default: null, choices: [], secret: false },
    { name: 'port', kind: 'number', required: true, default: '587', choices: [], secret: false },
    { name: 'security', kind: 'choice', required: false, default: 'starttls', choices: ['starttls', 'tls', 'none'], secret: false },
    { name: 'user', kind: 'text', required: false, default: null, choices: [], secret: false },
    { name: 'password', kind: 'secret', required: false, default: null, choices: [], secret: true },
    { name: 'from', kind: 'text', required: true, default: null, choices: [], secret: false },
    { name: 'to', kind: 'list', required: true, default: null, choices: [], secret: false }
  ]
};

const webhook: NotificationKind = {
  kind: 'webhook',
  fields: [
    { name: 'url', kind: 'secret', required: true, default: null, choices: [], secret: true },
    { name: 'bearertoken', kind: 'secret', required: false, default: null, choices: [], secret: true },
    { name: 'allowHttp', kind: 'switch', required: false, default: 'false', choices: [], secret: false }
  ]
};

const options: NotificationOptions = {
  kinds: [email, webhook],
  events: ['backup.failed', 'backup.completed-with-errors', 'backup.succeeded', 'restore.failed', 'restore.completed-with-errors', 'restore.succeeded'],
  defaultEvents: ['backup.failed', 'backup.completed-with-errors', 'restore.failed', 'restore.completed-with-errors'],
  languages: ['en', 'tr']
};

const hookAddress = ['https:', '', 'hooks.example.com', 'x'].join('/');

const kit = {
  t: (key: string, params?: Record<string, string | number>) => (params === undefined ? key : `${key}:${Object.values(params).join('/')}`),
  plural: (key: string, count: number) => `${key}:${count}`
};

function channel(patch: Partial<NotificationChannel> = {}): NotificationChannel {
  return {
    id: 'ops',
    name: 'Operations',
    kind: 'email',
    enabled: true,
    language: 'tr',
    events: ['backup.failed', 'restore.failed'],
    sourceIds: null,
    settings: { host: 'smtp.example.com', port: 465, security: 'tls', from: 'laganor@example.com', to: ['ops@example.com', 'dba@example.com'] },
    secrets: [{ name: 'password', set: true }],
    lastDelivery: null,
    lastDeliveredUtc: null,
    createdUtc: '2026-12-04T00:00:00Z',
    updatedUtc: '2026-12-04T00:00:00Z',
    version: 3,
    ...patch
  } as NotificationChannel;
}

describe('channel form', () => {
  it('starts a new channel from the defaults the server gives', () => {
    const form = newChannelForm(email, options, 'tr');

    expect(form).toMatchObject({ id: null, kind: 'email', language: 'tr', scope: 'all', events: options.defaultEvents });
    expect(form.values).toMatchObject({ port: '587', security: 'starttls', host: '', password: '' });
    expect(newChannelForm(webhook, options, 'de')).toMatchObject({ language: 'en', flags: { allowHttp: false } });
  });

  it('reads a stored channel without ever holding a stored secret', () => {
    const form = channelFormOf(channel({ sourceIds: ['erp'] }), email);

    expect(form).toMatchObject({ id: 'ops', scope: 'chosen', sourceIds: ['erp'], language: 'tr' });
    expect(form.values).toMatchObject({ host: 'smtp.example.com', port: '465', to: 'ops@example.com\ndba@example.com', password: '', user: '' });
  });

  it('builds the request with typed settings and only the secrets that were typed', () => {
    const form = channelFormOf(channel(), email);
    form.values.to = ' ops@example.com; dba@example.com,\n\n oncall@example.com ';
    form.events = ['restore.failed', 'backup.failed'];

    const request = channelRequestOf(form, email, options.events);

    expect(request).toEqual({
      name: 'Operations',
      kind: null,
      language: 'tr',
      events: ['backup.failed', 'restore.failed'],
      sourceIds: [],
      settings: { host: 'smtp.example.com', port: 465, security: 'tls', from: 'laganor@example.com', to: ['ops@example.com', 'dba@example.com', 'oncall@example.com'] },
      secrets: {}
    });

    const created = newChannelForm(webhook, options, 'en');
    created.name = ' Hook ';
    created.values.url = ` ${hookAddress} `;
    created.scope = 'chosen';
    created.sourceIds = ['erp'];
    expect(channelRequestOf(created, webhook, options.events)).toMatchObject({
      name: 'Hook',
      kind: 'webhook',
      sourceIds: ['erp'],
      settings: { allowHttp: false },
      secrets: { url: hookAddress }
    });
  });

  it('keeps a port that is not a number as text so that the server names the field', () => {
    const form = channelFormOf(channel(), email);
    form.values.port = '58x';

    expect((channelRequestOf(form, email, options.events).settings as Record<string, unknown>).port).toBe('58x');
  });

  it('names every missing value by the field the server would name', () => {
    const form = newChannelForm(webhook, options, 'en');
    form.events = [];
    form.scope = 'chosen';

    expect(channelFormIssues(form, webhook, [], kit).map((issue) => issue.field)).toEqual(['name', 'secrets.url', 'events', 'sourceIds']);
    form.name = 'Hook';
    form.events = ['backup.failed'];
    form.sourceIds = ['erp'];
    expect(channelFormIssues(form, webhook, ['url'], kit)).toEqual([]);
  });

  it('splits a list on lines, commas and semicolons', () => {
    expect(listItems('a@x.io, b@x.io;c@x.io\n\n d@x.io ')).toEqual(['a@x.io', 'b@x.io', 'c@x.io', 'd@x.io']);
  });
});

describe('channel summaries', () => {
  it('says which results a channel carries', () => {
    expect(eventsSummary(options.events, options, kit)).toBe('notify.events.all');
    expect(eventsSummary([...options.defaultEvents].reverse(), options, kit)).toBe('notify.events.problems');
    expect(eventsSummary(['backup.failed'], options, kit)).toBe('notify.event.backup.failed');
    expect(eventsSummary(['backup.failed', 'backup.succeeded'], options, kit)).toBe('notify.events.some:2/6');
  });

  it('says which sources a channel covers', () => {
    const names = new Map([['erp', 'ERP production']]);

    expect(scopeSummary(channel(), names, kit)).toBe('notify.scope.all');
    expect(scopeSummary(channel({ sourceIds: ['erp', 'gone'] }), names, kit)).toBe('ERP production, gone');
    expect(scopeSummary(channel({ sourceIds: ['a', 'b', 'c'] }), names, kit)).toBe('notify.scope.count:3');
  });

  it('never calls a channel delivered before a message went out', () => {
    const failed = { outcome: 'failed' } as NotificationChannel['lastDelivery'];
    const delivered = { outcome: 'delivered' } as NotificationChannel['lastDelivery'];

    expect(channelState(channel())).toBe('none');
    expect(channelState(channel({ lastDelivery: delivered }))).toBe('delivered');
    expect(channelState(channel({ lastDelivery: failed }))).toBe('failed');
    expect(channelState(channel({ lastDelivery: failed, enabled: false }))).toBe('off');
    expect(channelsTone([channel(), channel({ lastDelivery: delivered })])).toBe('none');
    expect(channelsTone([channel({ lastDelivery: failed })])).toBe('warn');
    expect(channelsTone([channel({ lastDelivery: failed, enabled: false })])).toBe('none');
  });

  it('lists the channels that would hear about a restore of a source', () => {
    const channels = [
      channel({ id: 'a' }),
      channel({ id: 'b', events: ['backup.failed'] }),
      channel({ id: 'c', enabled: false }),
      channel({ id: 'd', sourceIds: ['crm'] }),
      channel({ id: 'e', sourceIds: ['erp'], events: ['restore.succeeded'] })
    ];

    expect(restoreRecipients(channels, 'erp').map((entry) => entry.id)).toEqual(['a', 'e']);
  });

  it('joins the reason of a failed message with what the receiver said', () => {
    expect(deliveryReason({ errorMessage: 'The receiver refused the message.', errorCode: 'notify.rejected', detail: 'HTTP 500' })).toBe('The receiver refused the message. (HTTP 500)');
    expect(deliveryReason({ errorCode: 'notify.failed' })).toBe('notify.failed');
    expect(deliveryReason({ detail: 'HTTP 500' })).toBe('HTTP 500');
    expect(deliveryReason({})).toBe('');
  });
});

describe('a field that applies only to some choices', () => {
  const withServer: NotificationKind = {
    kind: 'email',
    fields: [
      { name: 'server', kind: 'choice', required: true, default: 'system', choices: ['own', 'system'], secret: false },
      { name: 'host', kind: 'text', required: true, default: null, choices: [], secret: false, visibleWhen: 'server=own|' },
      { name: 'password', kind: 'secret', required: false, default: null, choices: [], secret: true, visibleWhen: 'server=own|' },
      { name: 'to', kind: 'list', required: true, default: null, choices: [], secret: false }
    ]
  };

  it('is shown for a listed value and for no value at all', () => {
    expect(fieldVisible({ visibleWhen: 'server=own|' }, { server: 'own' })).toBe(true);
    expect(fieldVisible({ visibleWhen: 'server=own|' }, {})).toBe(true);
    expect(fieldVisible({ visibleWhen: 'server=own|' }, { server: 'system' })).toBe(false);
    expect(fieldVisible({ visibleWhen: null }, { server: 'system' })).toBe(true);
  });

  it('is neither checked nor sent while it does not apply', () => {
    const form = { ...newChannelForm(withServer, { ...options, kinds: [withServer] }, 'en'), name: 'Ops' };
    form.values = { ...form.values, host: 'smtp.example.com', password: 'kept-out', to: 'ops@example.com' };

    const request = channelRequestOf(form, withServer, []);

    expect(form.values.server).toBe('system');
    expect(request.settings).toEqual({ server: 'system', to: ['ops@example.com'] });
    expect(request.secrets).toEqual({});
    expect(channelFormIssues({ ...form, values: { ...form.values, host: '' } }, withServer, [], { t: (key: string) => key }).map((issue) => issue.field)).toEqual([]);
  });

  it('keeps the first choice for a saved channel that has no value for the choice yet', () => {
    const saved = { id: 'ops', name: 'Ops', kind: 'email', enabled: true, language: 'en', events: [], sourceIds: null, settings: { host: 'smtp.example.com', to: ['ops@example.com'] }, secrets: [] } as unknown as NotificationChannel;

    const form = channelFormOf(saved, withServer);

    expect(form.values.server).toBe('own');
    expect(fieldVisible(withServer.fields[1]!, form.values)).toBe(true);
  });
});
