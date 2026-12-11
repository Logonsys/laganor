import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Me } from './api/types';
import { chooseLanguage, session } from './app.svelte';
import { i18n } from './i18n.svelte';

function me(language: string): Me {
  return { user: { id: 'u1', userName: 'admin', language }, authenticationMethod: 'session', effectiveRole: 'administrator', csrfToken: 'csrf' } as unknown as Me;
}

describe('chooseLanguage', () => {
  const saved: string[] = [];

  beforeEach(() => {
    saved.length = 0;
    session.signedIn(me('en'));
    i18n.setLanguage('en');
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
        const language = (JSON.parse(String(init?.body)) as { language: string }).language;
        await new Promise((resolve) => setTimeout(resolve, 20));
        saved.push(language);
        return new Response(JSON.stringify(me(language).user), { status: 200, headers: { 'Content-Type': 'application/json' } });
      })
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    session.clear();
    i18n.setLanguage('en');
  });

  it('stores the last choice when two choices follow each other quickly', async () => {
    const first = chooseLanguage('tr');
    const second = chooseLanguage('en');
    await Promise.all([first, second]);

    expect(i18n.language).toBe('en');
    expect(saved).toEqual(['tr', 'en']);
    expect(session.me?.user.language).toBe('en');
  });

  it('sends nothing when the choice is already stored', async () => {
    await chooseLanguage('en');

    expect(saved).toEqual([]);
  });
});
