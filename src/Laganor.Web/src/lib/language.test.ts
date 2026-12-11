import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Me } from './api/types';
import { applyUserLanguage, chooseLanguage, session, unsavedLanguageKey } from './app.svelte';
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
    localStorage.removeItem(unsavedLanguageKey);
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

  it('forgets the unsaved mark once the server has stored the choice', async () => {
    await chooseLanguage('tr');

    expect(saved).toEqual(['tr']);
    expect(localStorage.getItem(unsavedLanguageKey)).toBeNull();
  });

  it('keeps a choice the server has not stored yet over the stored language after a reload, and sends it again', async () => {
    i18n.setLanguage('en');
    localStorage.setItem(unsavedLanguageKey, 'en');
    session.signedIn(me('tr'));

    applyUserLanguage(me('tr'));

    expect(i18n.language).toBe('en');
    await vi.waitFor(() => expect(session.me?.user.language).toBe('en'));
    expect(saved).toEqual(['en']);
    expect(localStorage.getItem(unsavedLanguageKey)).toBeNull();
  });

  it('applies the stored language when no choice is waiting to be saved', () => {
    i18n.setLanguage('en');
    session.signedIn(me('tr'));

    applyUserLanguage(me('tr'));

    expect(i18n.language).toBe('tr');
    expect(saved).toEqual([]);
  });

  it('ignores an unsaved mark for a language that is no longer selected', () => {
    i18n.setLanguage('en');
    localStorage.setItem(unsavedLanguageKey, 'tr');
    session.signedIn(me('tr'));

    applyUserLanguage(me('tr'));

    expect(i18n.language).toBe('tr');
    expect(localStorage.getItem(unsavedLanguageKey)).toBe('tr');
  });
});
