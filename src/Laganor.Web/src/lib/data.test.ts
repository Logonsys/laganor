import { afterEach, describe, expect, it, vi } from 'vitest';
import { ShellData } from './data.svelte';
import { i18n } from './i18n.svelte';

const hints: Record<string, string> = { en: 'Needs a permission.', tr: 'Bir yetki gerekir.' };

function serve(): void {
  vi.stubGlobal('fetch', async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const language = new Headers(init?.headers).get('Accept-Language') ?? 'en';
    if (url.endsWith('/engines')) {
      return Response.json([{ id: 'sqlserver', permissionsHint: hints[language.slice(0, 2)] }]);
    }
    return Response.json(url.includes('/operations') ? { items: [], total: 0, offset: 0, limit: 1 } : []);
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
  i18n.setLanguage('en');
});

describe('shell data', () => {
  it('reads the texts of the database engines again when the language changes', async () => {
    serve();
    i18n.setLanguage('en');
    const data = new ShellData('administrator');
    await data.refreshLocalized();
    expect(data.engines.data?.[0]?.permissionsHint).toBe('Needs a permission.');

    i18n.setLanguage('tr');
    await data.refreshLocalized();
    expect(data.engines.data?.[0]?.permissionsHint).toBe('Bir yetki gerekir.');
  });
});
