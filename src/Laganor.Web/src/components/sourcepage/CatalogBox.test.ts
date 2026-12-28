import { fireEvent, render, screen } from '@testing-library/svelte';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { api } from '../../lib/app.svelte';
import { i18n } from '../../lib/i18n.svelte';
import CatalogBox from './CatalogBox.svelte';

vi.mock('../../lib/context', () => ({ useShell: () => ({ targets: { data: [{ id: 'nas', name: 'NAS', enabled: true }] } }) }));

const artifact = {
  id: 'full-1',
  sourceId: 'erp',
  engineId: 'sqlserver',
  unit: 'Sales',
  unitKind: 'database',
  backupKind: 'full',
  startedUtc: '2026-12-01T03:00:00Z',
  finishedUtc: '2026-12-01T03:01:00Z',
  plaintextSize: 4096,
  plaintextSha256: 'ab',
  encrypted: false,
  copyOnly: false,
  heldUtc: null,
  copies: [{ targetId: 'nas', state: 'committed', ciphertextSize: 4096, committedUtc: '2026-12-01T03:01:00Z', retainUntilUtc: null }]
};

async function openDelete(context: () => Promise<unknown>): Promise<HTMLElement> {
  vi.spyOn(api, 'page').mockResolvedValue({ data: { items: [artifact], total: 1, offset: 0, limit: 25 } } as never);
  vi.spyOn(api, 'get').mockImplementation((async (path: string) => (path.endsWith('/context') ? { data: await context() } : { data: artifact })) as never);
  render(CatalogBox, { props: { sourceId: 'erp', units: ['Sales'], canOperate: true, canAdminister: true } });
  const row = await screen.findByRole('rowheader', { name: /Sales/ });
  await fireEvent.click(row.closest('tr')!.querySelector('button')!);
  await fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
  return screen.findByRole('alertdialog');
}

const links = (dependents: { backupKind: string; count: number }[]) => ({ artifactId: 'full-1', parentArtifactId: null, dependents, retention: [] });

describe('deleting a backup from the catalog', () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    i18n.setLanguage('en');
  });

  it('names the stored backups that can no longer be restored without it', async () => {
    const dialog = await openDelete(async () => links([{ backupKind: 'differential', count: 2 }, { backupKind: 'log', count: 96 }]));
    await vi.waitFor(() => expect(dialog.textContent).toMatch(/Other stored backups depend on it and can no longer be restored without it: 2 .*, 96 /));
    i18n.setLanguage('tr');
    await vi.waitFor(() => expect(dialog.textContent).toMatch(/bu yedek olmadan geri .*: 2 .*, 96 /));
  });

  it('says nothing about other backups when none depends on it', async () => {
    const dialog = await openDelete(async () => links([]));
    await vi.waitFor(() => expect(dialog.textContent).not.toContain('is not known yet'));
    expect(dialog.textContent).not.toContain('Other stored backups');
    expect(dialog.textContent).toContain('This cannot be undone.');
  });

  it('says that it does not know when the dependent backups could not be read', async () => {
    const dialog = await openDelete(() => Promise.reject(new Error('offline')));
    expect(dialog.textContent).toContain('Whether other stored backups depend on it is not known yet.');
  });
});
