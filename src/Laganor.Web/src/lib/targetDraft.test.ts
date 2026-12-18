import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { s3Kind } from '../components/target/fixtures';
import { i18n } from './i18n.svelte';
import { TargetDraftState } from './targetDraft.svelte';

const notFound = (): Response =>
  Response.json({ type: 'about:blank', title: 'Not found.', status: 404, code: 'api.not-found' }, { status: 404, headers: { 'Content-Type': 'application/problem+json' } });

function serve(): { live: Set<string>; calls: string[] } {
  const live = new Set<string>();
  const calls: string[] = [];
  let next = 1;
  vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    calls.push(`${method} ${url}`);
    if (method === 'POST' && url.endsWith('/storage-target-drafts')) {
      const id = `t${next++}`;
      live.add(id);
      const body = JSON.parse(String(init?.body ?? '{}')) as { secrets?: Record<string, string> | null };
      const secrets = s3Kind.secretNames.map((name) => ({ name, set: typeof body.secrets?.[name] === 'string' }));
      return Response.json({ id, kind: 's3', name: 'Offsite', effectiveId: 'offsite', settings: {}, secrets, diagnostics: [] });
    }
    const id = /storage-target-drafts\/([^/]+)/.exec(url)?.[1] ?? '';
    if (!live.has(id)) {
      return notFound();
    }
    if (url.endsWith('/test-connection')) {
      return Response.json({ success: true, elapsedMilliseconds: 4, detail: null, diagnostic: null, freeBytes: null });
    }
    return Response.json({ id, kind: 's3', name: 'Offsite', effectiveId: 'offsite', settings: {}, secrets: [], diagnostics: [] });
  });
  return { live, calls };
}

describe('a storage target draft', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.unstubAllGlobals());

  it('runs the action again on a new draft when the server lost the old one and nothing typed went with it', async () => {
    const { live, calls } = serve();
    const target = new TargetDraftState(() => [s3Kind], i18n.t);
    target.start(s3Kind);

    await target.testConnection();
    live.clear();
    calls.length = 0;
    await target.testConnection();

    expect(target.failure).toBeNull();
    expect(target.draft?.id).toBe('t2');
    expect(calls).toContain('POST /api/v1/storage-target-drafts/t2/test-connection');
  });

  it('asks for the secrets again when they went with the old draft', async () => {
    const { live, calls } = serve();
    const target = new TargetDraftState(() => [s3Kind], i18n.t);
    target.start(s3Kind);
    target.form = { ...target.form, secrets: { 'secret-access-key': 'typed-once' } };

    await target.testConnection();
    expect(target.secretStored('secret-access-key')).toBe(true);
    live.clear();
    calls.length = 0;
    await target.testConnection();

    expect(target.draft?.id).toBe('t2');
    expect(target.failure?.error.title).toBe(i18n.t('addTarget.draftExpired'));
    expect(calls).not.toContain('POST /api/v1/storage-target-drafts/t2/test-connection');
  });
});
