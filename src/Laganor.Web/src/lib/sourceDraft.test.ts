import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Engine } from './api/types';
import { i18n } from './i18n.svelte';
import { SourceDraftState } from './sourceDraft.svelte';

const sqlServer = { id: 'sqlserver', requiresSharedStaging: true, supportsProvisioning: true, signInModes: ['password'], displayName: 'SQL Server', defaultPort: 1433, settings: [], backupMethods: [] } as unknown as Engine;

const notFound = (): Response =>
  Response.json({ type: 'about:blank', title: 'Not found.', status: 404, code: 'api.not-found' }, { status: 404, headers: { 'Content-Type': 'application/problem+json' } });

describe('a source draft', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('opens a new draft and runs the action again when the server lost the old one', async () => {
    const live = new Set<string>();
    const calls: string[] = [];
    let next = 1;
    vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push(`${method} ${url}`);
      if (method === 'POST' && url.endsWith('/source-drafts')) {
        const id = `d${next++}`;
        live.add(id);
        const body = JSON.parse(String(init?.body ?? '{}')) as { password?: string | null };
        return Response.json({ id, engine: 'sqlserver', effectiveId: 'erp', passwordSet: typeof body.password === 'string' && body.password !== '' });
      }
      const id = /source-drafts\/([^/]+)/.exec(url)?.[1] ?? '';
      if (!live.has(id)) {
        return notFound();
      }
      if (url.endsWith('/test-connection')) {
        return Response.json({ success: true, productName: 'SQL Server', productVersion: '17.0', edition: null, loginName: 'laganor-demo', elapsedMilliseconds: 3, diagnostic: null, detail: null });
      }
      if (url.endsWith('/staging')) {
        return Response.json({ required: false });
      }
      return Response.json({ id, engine: 'sqlserver', effectiveId: 'erp', databases: [] });
    });
    const state = new SourceDraftState(() => [sqlServer], i18n.t);
    state.start(sqlServer);

    await state.testConnection();
    expect(state.draft?.id).toBe('d1');
    live.clear();
    calls.length = 0;

    await state.testConnection();

    expect(state.failure).toBeNull();
    expect(state.test?.success).toBe(true);
    expect(state.draft?.id).toBe('d2');
    expect(calls.slice(0, 4)).toEqual([
      'POST /api/v1/source-drafts/d1/test-connection',
      'PUT /api/v1/source-drafts/d1',
      'POST /api/v1/source-drafts',
      'POST /api/v1/source-drafts/d2/test-connection'
    ]);
  });

  it('asks for the password again instead of signing in without it', async () => {
    const live = new Set<string>();
    const calls: string[] = [];
    let next = 1;
    vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push(`${method} ${url}`);
      if (method === 'POST' && url.endsWith('/source-drafts')) {
        const id = `d${next++}`;
        live.add(id);
        const body = JSON.parse(String(init?.body ?? '{}')) as { password?: string | null };
        return Response.json({ id, engine: 'sqlserver', effectiveId: 'erp', passwordSet: typeof body.password === 'string' && body.password !== '' });
      }
      const id = /source-drafts\/([^/]+)/.exec(url)?.[1] ?? '';
      if (!live.has(id)) {
        return notFound();
      }
      if (url.endsWith('/test-connection')) {
        return Response.json({ success: true, productName: 'SQL Server', productVersion: '17.0', edition: null, loginName: 'laganor-demo', elapsedMilliseconds: 3, diagnostic: null, detail: null });
      }
      return Response.json(url.endsWith('/staging') ? { required: false } : { id, engine: 'sqlserver', effectiveId: 'erp', databases: [] });
    });
    const state = new SourceDraftState(() => [sqlServer], i18n.t);
    state.start(sqlServer);
    state.form = { ...state.form, signIn: 'password', userName: 'laganor-demo', password: 'typed-once' };

    await state.testConnection();
    expect(state.passwordStored).toBe(true);
    live.clear();
    calls.length = 0;

    await state.testConnection();

    expect(state.draft?.id).toBe('d2');
    expect(state.failure?.error.title).toBe(i18n.t('addSource.draftExpired'));
    expect(calls).not.toContain('POST /api/v1/source-drafts/d2/test-connection');
  });
});
