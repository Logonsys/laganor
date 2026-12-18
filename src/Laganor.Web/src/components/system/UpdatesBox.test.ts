import { fireEvent, render, screen, waitFor } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '../../lib/i18n.svelte';
import { announcedUpdate, updateHowTo, updateState } from '../../lib/updates';
import UpdatesBox from './UpdatesBox.svelte';

interface Call {
  method: string;
  url: string;
  body: unknown;
}

const releases = ['https:', '', 'github.com', 'logonsys', 'laganor', 'releases'].join('/');
const unchecked = { state: 'unchecked', currentVersion: '1.3.0', security: false };
const available = {
  state: 'available',
  currentVersion: '1.3.0',
  latestVersion: '1.4.0',
  published: '2026-12-20T10:00:00Z',
  security: false,
  notes: `${releases}/tag/v1.4.0`,
  checkedUtc: '2026-12-21T09:00:00Z',
  error: null
};

function serve(check: Record<string, unknown> = available): Call[] {
  const calls: Call[] = [];
  let settings: Record<string, unknown> = { enabled: true, feed: `${releases}/latest/download/release.json` };
  vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : null;
    calls.push({ method, url, body });
    const json = (value: unknown, headers: Record<string, string> = {}): Response =>
      new Response(JSON.stringify(value), { status: 200, headers: { 'Content-Type': 'application/json', ...headers } });
    if (url.endsWith('/settings/updates')) {
      if (method === 'PUT') {
        settings = body as Record<string, unknown>;
      }
      return json(settings, { ETag: method === 'PUT' ? '"2"' : '"1"' });
    }
    if (url.endsWith('/system/updates/check')) {
      return json(check);
    }
    return json(settings.enabled === false ? { state: 'disabled', currentVersion: '1.3.0', security: false } : unchecked);
  });
  return calls;
}

describe('updates box', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('checks at once and says how this installation is updated', async () => {
    const calls = serve();
    let checked = 0;
    render(UpdatesBox, { administrator: true, runMode: 'WindowsService', onchecked: () => checked++ });

    await screen.findByText('The first check runs a few minutes after Laganor starts.');
    await fireEvent.click(screen.getByRole('button', { name: 'Check now' }));

    await screen.findByText('Laganor 1.4.0 is out.', { selector: '.strong' });
    expect(screen.getByText(/Download the MSI of the new version and run it/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Release notes and downloads of 1.4.0' }).getAttribute('href')).toBe(`${releases}/tag/v1.4.0`);
    expect(calls.some((call) => call.method === 'POST' && call.url.endsWith('/system/updates/check'))).toBe(true);
    expect(checked).toBe(1);
  });

  it('turns the check off and refuses to check while it is off', async () => {
    const calls = serve();
    render(UpdatesBox, { administrator: true, runMode: 'Console' });

    const toggle = await screen.findByRole('switch', { name: 'Check every day' });
    await fireEvent.click(toggle);
    await fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(screen.getByText('The check is turned off; no request is sent.', { selector: '.strong, span' })).toBeTruthy());
    expect(calls.find((call) => call.method === 'PUT')?.body).toEqual({ enabled: false, feed: `${releases}/latest/download/release.json` });
    expect(screen.getByRole('button', { name: 'Check now' })).toHaveProperty('disabled', true);
  });

  it('offers no check in a build without a release key', async () => {
    serve();
    vi.stubGlobal('fetch', async (input: RequestInfo | URL) => {
      const url = String(input);
      const body = url.endsWith('/settings/updates')
        ? { enabled: true, feed: `${releases}/latest/download/release.json` }
        : { state: 'disabled', currentVersion: '1.3.0', security: false, error: 'updates.no-key' };
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"1"' } });
    });
    render(UpdatesBox, { administrator: true, runMode: 'Console' });

    await screen.findByText(/This build carries no key/);
    expect(screen.getByRole('button', { name: 'Check now' })).toHaveProperty('disabled', true);
  });

  it('shows a viewer the state without the form', async () => {
    serve();
    render(UpdatesBox, { administrator: false, runMode: null });

    await screen.findByText('The first check runs a few minutes after Laganor starts.');
    expect(screen.queryByRole('button', { name: 'Check now' })).toBeNull();
    expect(screen.queryByRole('switch')).toBeNull();
  });
});

describe('update texts', () => {
  beforeEach(() => i18n.setLanguage('en'));

  it('names a security release in red and the way each run mode updates', () => {
    expect(updateState({ ...available, security: true }, i18n.t)).toEqual({ text: 'Laganor 1.4.0 is out and fixes security problems: update soon.', tone: 'bad' });
    expect(updateState({ ...available, state: 'invalid', error: 'updates.signature-invalid' }, i18n.t).tone).toBe('bad');
    expect(updateHowTo('Systemd', i18n.t)).toContain('deb or rpm');
    expect(updateHowTo(null, i18n.t)).toContain('docker compose pull');
  });

  it('reads the announced version from the overview warnings', () => {
    expect(announcedUpdate([])).toBeNull();
    expect(announcedUpdate([{ code: 'overview.update-available', severity: 'information', message: 'A newer version of Laganor is out.', subject: '1.4.0' }])).toEqual({ version: '1.4.0', security: false });
    expect(announcedUpdate([{ code: 'overview.security-update-available', severity: 'warning', message: 'x', subject: '1.4.1' }])).toEqual({ version: '1.4.1', security: true });
  });
});
