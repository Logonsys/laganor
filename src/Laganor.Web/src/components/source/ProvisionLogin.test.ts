import { fireEvent, render, screen } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Engine, SourceDraft } from '../../lib/api/types';
import { i18n } from '../../lib/i18n.svelte';
import { SourceDraftState } from '../../lib/sourceDraft.svelte';
import ProvisionLogin from './ProvisionLogin.svelte';

const sqlServer = { id: 'sqlserver', requiresSharedStaging: true, supportsProvisioning: true, signInModes: ['password'], displayName: 'SQL Server', defaultPort: 1433, settings: [], backupMethods: [] } as unknown as Engine;

function source(): SourceDraftState {
  const state = new SourceDraftState(() => [sqlServer], i18n.t);
  state.start(sqlServer);
  state.draft = { id: 'd1', engine: 'sqlserver', effectiveId: 'erp' } as unknown as SourceDraft;
  return state;
}

describe('creating the backup login', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('signs in as sysadmin once, creates the login and tests the connection with it', async () => {
    const bodies: string[] = [];
    const calls: string[] = [];
    vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      calls.push(`${init?.method ?? 'GET'} ${url}`);
      if (url.endsWith('/provision')) {
        bodies.push(String(init?.body));
        return Response.json({ success: true, loginCreated: true, loginName: 'laganor_backup', granted: ['erp', 'crm'], failed: [], draft: { id: 'd1', engine: 'sqlserver', effectiveId: 'erp', passwordSet: true } });
      }
      if (url.endsWith('/test-connection')) {
        return Response.json({ success: true, productName: 'SQL Server', productVersion: '16.0', edition: null, loginName: 'laganor_backup', elapsedMilliseconds: 3, diagnostic: null, detail: null });
      }
      return Response.json({ id: 'd1', engine: 'sqlserver', effectiveId: 'erp', databases: [] });
    });
    const state = source();
    render(ProvisionLogin, { source: state });

    await fireEvent.click(screen.getByRole('button', { name: 'Create the login for me' }));
    expect(screen.getByText('Used once, not stored.')).toBeTruthy();
    await fireEvent.input(screen.getByLabelText('Sysadmin password'), { target: { value: 'admin-pass' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Create login' }));

    await screen.findByText('Created laganor_backup; backup rights in 2 databases.');
    expect(JSON.parse(bodies[0] ?? '{}')).toMatchObject({ adminUserName: 'sa', adminPassword: 'admin-pass', loginName: null });
    expect(state.form).toMatchObject({ signIn: 'password', userName: 'laganor_backup', password: '' });
    await vi.waitFor(() => expect(calls).toContain('POST /api/v1/source-drafts/d1/test-connection'));
  });

  it('says so when the login already exists', async () => {
    vi.stubGlobal('fetch', async (input: RequestInfo | URL) =>
      String(input).endsWith('/provision')
        ? Response.json({ type: 'about:blank', title: 'The login exists. Enter its password or choose another name.', status: 409, code: 'source.provision-login-exists' }, { status: 409, headers: { 'Content-Type': 'application/problem+json' } })
        : Response.json({ id: 'd1', engine: 'sqlserver', effectiveId: 'erp' }));
    render(ProvisionLogin, { source: source() });

    await fireEvent.click(screen.getByRole('button', { name: 'Create the login for me' }));
    await fireEvent.click(screen.getByRole('button', { name: 'Create login' }));

    expect(await screen.findByText('The login exists. Enter its password or choose another name.')).toBeTruthy();
  });
});
