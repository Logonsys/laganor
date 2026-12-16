import { fireEvent, render, screen } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '../../lib/i18n.svelte';
import { NotificationsPageState } from '../../lib/notificationsPage.svelte';
import MailServerBox from './MailServerBox.svelte';

interface Call {
  method: string;
  url: string;
  body: unknown;
}

function serve(): Call[] {
  const calls: Call[] = [];
  let settings: Record<string, unknown> = { host: null, port: 587, security: 'starttls', user: null, from: null };
  let passwordSet = false;
  vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : null;
    calls.push({ method, url, body });
    const json = (value: unknown, headers: Record<string, string> = {}): Response =>
      new Response(JSON.stringify(value), { status: 200, headers: { 'Content-Type': 'application/json', ...headers } });
    if (url.endsWith('/settings/mailServer')) {
      if (method === 'PUT') {
        settings = body as Record<string, unknown>;
      }
      return json(settings, { ETag: '"2"' });
    }
    if (url.endsWith('/system/mail-server/password')) {
      passwordSet = method === 'PUT';
    }
    if (url.endsWith('/system/mail-server/test')) {
      return json({ channelId: 'mail-server', outcome: 'delivered', attempts: 1 });
    }
    if (url.endsWith('/notification-options')) {
      return json({ kinds: [], events: [], defaultEvents: [], languages: ['en'] });
    }
    return json({ configured: settings.host != null && settings.from != null, passwordSet });
  });
  return calls;
}

describe('mail server box', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('saves the server with its password once and sends a test only after saving', async () => {
    const calls = serve();
    const page = new NotificationsPageState();
    await page.loadMailServer();
    render(MailServerBox, { page, administrator: true });

    expect(screen.getByText('Not set up')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Send a test' })).toHaveProperty('disabled', true);
    await fireEvent.input(screen.getByRole('textbox', { name: 'Mail server' }), { target: { value: 'smtp.example.com' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(screen.getByText('This value is required.')).toBeTruthy();

    await fireEvent.input(screen.getByLabelText('User name'), { target: { value: 'relay' } });
    await fireEvent.input(screen.getByLabelText('Password'), { target: { value: 'relay-secret' } });
    await fireEvent.input(screen.getByLabelText('Sender'), { target: { value: 'backups@example.com' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(screen.getByText('The mail server settings are saved.')).toBeTruthy());

    expect(calls.find((call) => call.method === 'PUT' && call.url.endsWith('/settings/mailServer'))?.body).toEqual({ host: 'smtp.example.com', port: 587, security: 'starttls', user: 'relay', from: 'backups@example.com' });
    expect(calls.find((call) => call.method === 'PUT' && call.url.endsWith('/system/mail-server/password'))?.body).toEqual({ password: 'relay-secret' });
    await vi.waitFor(() => expect(screen.getByText('Set up')).toBeTruthy());
    await fireEvent.input(screen.getByLabelText('Test recipient'), { target: { value: 'ops@example.com' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Send a test' }));
    await vi.waitFor(() => expect(screen.getByText('A test message went to ops@example.com.')).toBeTruthy());
    expect(calls.find((call) => call.url.endsWith('/system/mail-server/test'))?.body).toEqual({ to: 'ops@example.com' });

    await fireEvent.click(screen.getByRole('button', { name: 'Remove the password' }));
    expect(screen.getByRole('alertdialog')).toBeTruthy();
    expect(calls.some((call) => call.method === 'DELETE')).toBe(false);
    await fireEvent.click(screen.getByRole('button', { name: 'Keep it' }));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    await fireEvent.click(screen.getByRole('button', { name: 'Remove the password' }));
    await fireEvent.click(screen.getByRole('alertdialog').querySelector('button.pri')!);
    await vi.waitFor(() => expect(screen.getByText('The password is removed.')).toBeTruthy());
    expect(calls.filter((call) => call.method === 'DELETE' && call.url.endsWith('/system/mail-server/password'))).toHaveLength(1);
  });

  it('shows the server and the sender without a form to other roles', async () => {
    serve();
    const page = new NotificationsPageState();
    await page.loadMailServer();
    render(MailServerBox, { page, administrator: false });

    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(screen.getAllByText('Not set up').length).toBeGreaterThan(0);
  });
});
