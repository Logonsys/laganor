import type { MailServerSettings } from './api/types';
import type { FieldIssue } from './setup';

export const securityModes = ['starttls', 'tls', 'none'] as const;

export interface MailServerForm {
  host: string;
  port: string;
  security: string;
  user: string;
  password: string;
  from: string;
}

export function mailServerFormOf(settings: MailServerSettings): MailServerForm {
  return {
    host: settings.host ?? '',
    port: String(settings.port ?? 587),
    security: settings.security ?? 'starttls',
    user: settings.user ?? '',
    password: '',
    from: settings.from ?? ''
  };
}

function textOrNull(value: string): string | null {
  const text = value.trim();
  return text === '' ? null : text;
}

export function mailServerSettingsOf(form: MailServerForm): MailServerSettings {
  return {
    host: textOrNull(form.host),
    port: /^[0-9]+$/.test(form.port.trim()) ? Number(form.port.trim()) : 0,
    security: form.security,
    user: textOrNull(form.user),
    from: textOrNull(form.from)
  };
}

export function mailServerDirty(form: MailServerForm, stored: MailServerSettings): boolean {
  const next = mailServerSettingsOf(form);
  const current = mailServerSettingsOf(mailServerFormOf(stored));
  return form.password !== '' || JSON.stringify(next) !== JSON.stringify(current);
}

export function mailServerFormIssues(form: MailServerForm, t: (key: string) => string): FieldIssue[] {
  const issues: FieldIssue[] = [];
  const host = form.host.trim();
  const from = form.from.trim();
  if (host === '' && from !== '') {
    issues.push({ field: 'host', text: t('notify.form.required') });
  }
  const port = Number(form.port.trim());
  if (!/^[0-9]+$/.test(form.port.trim()) || port < 1 || port > 65535) {
    issues.push({ field: 'port', text: t('mailServer.form.portInvalid') });
  }
  if (form.security === 'none' && form.user.trim() !== '') {
    issues.push({ field: 'security', text: t('mailServer.form.insecure') });
  }
  if (from === '' && host !== '') {
    issues.push({ field: 'from', text: t('notify.form.required') });
  }
  return issues;
}

export function mailServerIssues(issues: readonly FieldIssue[]): FieldIssue[] {
  return issues.map((issue) => ({ ...issue, field: issue.field.replace(/^mailServer\./, '') }));
}
