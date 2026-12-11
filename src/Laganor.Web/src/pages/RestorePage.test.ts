import { render } from '@testing-library/svelte';
import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { api, session } from '../lib/app.svelte';
import { ShellData } from '../lib/data.svelte';
import RestorePage from './RestorePage.svelte';
import RestoreHarness from './RestoreHarness.test.svelte';

describe('restore page', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    session.me = null;
  });

  it('loads the restore options once the role is known, also when the page was opened before the session', () => {
    const requested: string[] = [];
    vi.spyOn(api, 'get').mockImplementation((path: string) => {
      requested.push(path);
      return new Promise(() => undefined);
    });
    session.me = null;
    const data = new ShellData('administrator');
    data.sources.data = [];

    render(RestoreHarness, { props: { data, page: RestorePage, id: 'warehouse' } });
    expect(requested).toEqual([]);

    session.me = { effectiveRole: 'operator' } as never;
    flushSync();
    expect(requested).toEqual(['/sources/warehouse/restore/options']);

    session.me = { effectiveRole: 'administrator' } as never;
    flushSync();
    expect(requested).toEqual(['/sources/warehouse/restore/options']);
  });
});
