import { describe, expect, it } from 'vitest';
import { mailServerDirty, mailServerFormIssues, mailServerFormOf, mailServerIssues, mailServerSettingsOf } from './mailServer';

const t = (key: string): string => key;

describe('mail server form', () => {
  it('turns stored settings into a form and back', () => {
    const stored = { host: 'smtp.example.com', port: 465, security: 'tls', user: null, from: 'backups@example.com' };

    const form = mailServerFormOf(stored);

    expect(form).toEqual({ host: 'smtp.example.com', port: '465', security: 'tls', user: '', password: '', from: 'backups@example.com' });
    expect(mailServerSettingsOf(form)).toEqual(stored);
    expect(mailServerDirty(form, stored)).toBe(false);
    expect(mailServerDirty({ ...form, password: 'secret' }, stored)).toBe(true);
    expect(mailServerDirty({ ...form, host: ' smtp.example.com ' }, stored)).toBe(false);
    expect(mailServerFormOf({})).toEqual({ host: '', port: '587', security: 'starttls', user: '', password: '', from: '' });
  });

  it('wants a server and a sender together, a real port and encryption with a user name', () => {
    const empty = mailServerFormOf({});

    expect(mailServerFormIssues(empty, t)).toEqual([]);
    expect(mailServerFormIssues({ ...empty, host: 'smtp.example.com' }, t).map((issue) => issue.field)).toEqual(['from']);
    expect(mailServerFormIssues({ ...empty, from: 'a@example.com' }, t).map((issue) => issue.field)).toEqual(['host']);
    expect(mailServerFormIssues({ ...empty, port: '70000' }, t).map((issue) => issue.field)).toEqual(['port']);
    expect(mailServerFormIssues({ ...empty, security: 'none', user: 'relay' }, t).map((issue) => issue.field)).toEqual(['security']);
  });

  it('places server refusals under the fields of the form', () => {
    expect(mailServerIssues([{ field: 'mailServer.from', text: 'x' }, { field: 'to', text: 'y' }])).toEqual([
      { field: 'from', text: 'x' },
      { field: 'to', text: 'y' }
    ]);
  });
});
