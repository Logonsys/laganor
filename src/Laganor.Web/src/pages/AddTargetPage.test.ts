import { fireEvent, render, screen } from '@testing-library/svelte';
import { describe, expect, it } from 'vitest';
import { folderKind, s3Kind } from '../components/target/fixtures';
import { session } from '../lib/app.svelte';
import { ShellData } from '../lib/data.svelte';
import AddTargetPage from './AddTargetPage.svelte';
import ShellHarness from './ShellHarness.test.svelte';

describe('add storage target page', () => {
  it('shows one step at a time with the step list and continues only when the step is done', async () => {
    const data = new ShellData('administrator');
    data.storageKinds.data = [folderKind, s3Kind];
    data.targets.data = [];
    session.me = { effectiveRole: 'administrator' } as never;
    render(ShellHarness, { props: { data, page: AddTargetPage } });
    expect(screen.getByRole('heading', { level: 1, name: 'Add a storage target' })).toBeTruthy();
    expect(screen.getByRole('heading', { level: 2, name: 'Kind and name' })).toBeTruthy();
    expect(screen.getAllByRole('region').map((region) => region.getAttribute('aria-label')).filter((label) => label !== null)).toEqual(['Kind and name']);
    const list = screen.getByRole('navigation', { name: 'Steps' });
    expect([...list.querySelectorAll('.lbl')].map((item) => item.textContent)).toEqual([
      'Kind and name',
      'Connection',
      'Test',
      'Protection against deletion',
      'Transfer',
      'Retention',
      'Checks and save'
    ]);
    const next = screen.getByRole('button', { name: 'Continue: Connection' }) as HTMLButtonElement;
    expect(next.disabled).toBe(true);
    expect(screen.getByText('Choose the kind and enter a name.')).toBeTruthy();
    await fireEvent.input(screen.getByLabelText('Name'), { target: { value: 'NAS share' } });
    expect(screen.getByRole('heading', { level: 2, name: 'Kind and name' })).toBeTruthy();
    expect(next.disabled).toBe(false);
  });
});