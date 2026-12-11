import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { initialLanguage, languageFromBrowser, readStoredLanguage, translate } from './i18n.svelte';
import { readStoredTheme } from './theme.svelte';

const themeInit = readFileSync(join(__dirname, '..', '..', 'public', 'theme-init.js'), 'utf8');

function memoryStorage(values: Record<string, string>): Pick<Storage, 'getItem'> {
  return { getItem: (name: string) => values[name] ?? null };
}

beforeEach(() => {
  localStorage.clear();
  document.documentElement.removeAttribute('data-theme');
  document.documentElement.removeAttribute('lang');
  vi.resetModules();
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe('language', () => {
  it('follows the browser until a language is chosen', () => {
    expect(languageFromBrowser(['tr-TR', 'en-US'])).toBe('tr');
    expect(languageFromBrowser(['TR'])).toBe('tr');
    expect(languageFromBrowser(['de-DE', 'tr-TR'])).toBe('en');
    expect(languageFromBrowser([])).toBe('en');
    expect(initialLanguage(memoryStorage({}), ['tr'])).toBe('tr');
    expect(initialLanguage(memoryStorage({ 'laganor.language': 'en' }), ['tr'])).toBe('en');
    expect(readStoredLanguage(memoryStorage({ 'laganor.language': 'de' }))).toBeNull();
    expect(readStoredLanguage({ getItem: () => { throw new Error('blocked'); } })).toBeNull();
  });

  it('is stored, applied to the document and survives a reload', async () => {
    const first = await import('./i18n.svelte');
    first.i18n.setLanguage('tr');
    expect(localStorage.getItem('laganor.language')).toBe('tr');
    expect(document.documentElement.lang).toBe('tr');
    expect(first.t('theme.dark')).toBe('Koyu');

    vi.resetModules();
    const second = await import('./i18n.svelte');
    expect(second.i18n.language).toBe('tr');
    second.i18n.setLanguage('en');
    expect(second.t('theme.dark')).toBe('Dark');
    expect(document.documentElement.lang).toBe('en');
  });

  it('fills placeholders and chooses plural forms', async () => {
    const { i18n } = await import('./i18n.svelte');
    i18n.setLanguage('en');
    expect(i18n.plural('topbar.warnings', 1)).toBe('1 warning');
    expect(i18n.plural('topbar.warnings', 2)).toBe('2 warnings');
    expect(translate({ a: 'Hello {name}, {missing}' }, {}, 'a', { name: 'admin' })).toBe('Hello admin, {missing}');
    expect(translate({}, { b: 'fallback' }, 'b')).toBe('fallback');
    expect(translate({}, {}, 'unknown.key')).toBe('unknown.key');
  });
});

describe('theme', () => {
  it('defaults to dark', async () => {
    const { theme } = await import('./theme.svelte');
    expect(theme.theme).toBe('dark');
    expect(document.documentElement.dataset.theme).toBe('dark');
    expect(readStoredTheme(memoryStorage({ 'laganor.theme': 'neon' }))).toBe('dark');
  });

  it('is stored, applied to the document and survives a reload', async () => {
    const first = await import('./theme.svelte');
    first.theme.setTheme('light');
    expect(localStorage.getItem('laganor.theme')).toBe('light');
    expect(document.documentElement.dataset.theme).toBe('light');

    vi.resetModules();
    const second = await import('./theme.svelte');
    expect(second.theme.theme).toBe('light');
  });
});

describe('pre-paint script', () => {
  const run = (): void => {
    new Function(themeInit)();
  };

  it('applies the stored theme and language before the application starts', () => {
    localStorage.setItem('laganor.theme', 'light');
    localStorage.setItem('laganor.language', 'tr');
    run();
    expect(document.documentElement.getAttribute('data-theme')).toBe('light');
    expect(document.documentElement.getAttribute('lang')).toBe('tr');
  });

  it('falls back to dark and the browser language', () => {
    vi.spyOn(navigator, 'languages', 'get').mockReturnValue(['tr-TR']);
    run();
    expect(document.documentElement.getAttribute('data-theme')).toBe('dark');
    expect(document.documentElement.getAttribute('lang')).toBe('tr');
  });
});
