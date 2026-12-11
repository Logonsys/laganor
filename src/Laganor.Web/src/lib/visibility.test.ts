import { render, screen } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import Dock from '../components/Dock.svelte';
import type { Role } from './api/types';
import { ShellData } from './data.svelte';
import { i18n } from './i18n.svelte';
import { allows, canReadAudit, canReadKeys, canReadSystem } from './permissions';

const roles: Role[] = ['viewer', 'operator', 'administrator'];
let requested: string[] = [];

function body(url: string): unknown {
  if (url.includes('/operations') || url.includes('/audit')) {
    return { items: [], offset: 0, limit: 25, total: 0 };
  }
  if (url.endsWith('/overview')) {
    return { generatedUtc: '2026-12-01T00:00:00Z', sources: [], targets: [], keys: { keyringAvailable: true, activeKeyId: null, keys: 0, unconfirmedEscrow: [] }, warnings: [], untracked: [] };
  }
  if (url.endsWith('/system/info')) {
    return { hostName: 'backup-01', version: '0.1.0' };
  }
  return [];
}

beforeEach(() => {
  requested = [];
  i18n.setLanguage('en');
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url.split('?')[0] ?? url);
      return new Response(JSON.stringify(body(url)), { status: 200, headers: { 'Content-Type': 'application/json' } });
    })
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('role-based visibility', () => {
  it('maps roles to policies', () => {
    expect(roles.map((role) => allows(role, 'read'))).toEqual([true, true, true]);
    expect(roles.map((role) => allows(role, 'operate'))).toEqual([false, true, true]);
    expect(roles.map((role) => allows(role, 'administer'))).toEqual([false, false, true]);
    expect(allows(null, 'read')).toBe(false);
    expect(roles.map(canReadKeys)).toEqual([false, false, true]);
    expect(roles.map(canReadAudit)).toEqual([false, true, true]);
    expect(roles.map(canReadSystem)).toEqual([true, true, true]);
  });

  it('asks for keys only as an administrator', async () => {
    for (const role of roles) {
      requested = [];
      await new ShellData(role).loadInventory();
      expect(requested.includes('/api/v1/keys'), role).toBe(role === 'administrator');
      expect(requested).toEqual(expect.arrayContaining(['/api/v1/system/info', '/api/v1/engines', '/api/v1/sources', '/api/v1/storage-targets', '/api/v1/overview']));
    }
  });

  it('reads the audit log only for operators and administrators', async () => {
    for (const role of roles) {
      requested = [];
      const data = new ShellData(role);
      data.watchAudit(true);
      await vi.waitFor(() => expect(requested.length > 0 || role === 'viewer').toBe(true));
      data.watchAudit(false);
      expect(requested.includes('/api/v1/audit'), role).toBe(role !== 'viewer');
    }
  });

  it('shows the events tab only to roles that may read events', () => {
    for (const role of roles) {
      const view = render(Dock, { props: { data: new ShellData(role), role, active: 'tasks', onselect: () => undefined } });
      const tabs = screen.getAllByRole('tab').map((tab) => tab.textContent);
      expect(tabs.includes('Events'), role).toBe(role !== 'viewer');
      expect(tabs).toEqual(expect.arrayContaining(['Recent tasks', 'Warnings']));
      view.unmount();
    }
  });
});
