import { fireEvent, render, screen } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RetentionPolicy, TargetKeep } from '../../../lib/api/types';
import { i18n } from '../../../lib/i18n.svelte';
import type { JobDraft, TargetEntry } from '../../../lib/jobs';
import type { JobsPageState } from '../../../lib/jobsPage.svelte';
import KeepBox from './KeepBox.svelte';

const days = (count: number): RetentionPolicy => ({ days: count, keepLastPerUnit: 1, keepDaily: null, keepWeekly: null, keepMonthly: null, keepYearly: null, keepPerDay: null });

function row(overrides: Partial<TargetKeep>): TargetKeep {
  return {
    targetId: 'drive',
    targetName: 'Google Drive',
    kind: 'google-drive',
    targetEnabled: true,
    usedByJob: true,
    writeHere: true,
    retention: days(30),
    retentionSource: 'target',
    targetRetention: days(30),
    lock: { supported: false, kind: 'none', mode: null, days: null, active: false },
    storedBytes: 0,
    projectedBytes: null,
    projectionBasis: 'none',
    projectionIsEstimate: false,
    projectedRestorePoints: null,
    oldestPointUtc: null,
    ...overrides
  } as TargetKeep;
}

const everyDay = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
const tiers = (daily: number, weekly: number, monthly: number, perDay: number | null = null): RetentionPolicy => ({ days: 0, keepLastPerUnit: 0, keepDaily: daily, keepWeekly: weekly, keepMonthly: monthly, keepYearly: 0, keepPerDay: perDay });

function page(keep: TargetKeep, form: Partial<JobDraft['form']> = {}, targets: TargetEntry[] | null = null): { jobs: JobsPageState; draft: JobDraft } {
  const draft = { key: 'nightly', base: null, live: null, form: { kind: 'full', repeat: 'on-days', days: everyDay, at: '03:00', interval: '', targets, ...form }, scheduleTouched: false } as unknown as JobDraft;
  const jobs = {
    drafts: [draft],
    plan: { keep: [{ jobId: 'nightly', targets: [keep] }], give: { databases: [] } },
    planning: false,
    planError: null,
    zone: 'UTC',
    update: (key: string, patch: Partial<JobDraft['form']>) => {
      draft.form = { ...draft.form, ...patch };
    },
    issueText: () => null
  } as unknown as JobsPageState;
  return { jobs, draft };
}

describe('storage and retention of a job', () => {
  beforeEach(() => i18n.setLanguage('en'));
  afterEach(() => vi.useRealTimers());

  it("names the target's own rule next to a rule the job sets for itself", () => {
    const { jobs, draft } = page(row({ retention: days(60), retentionSource: 'job' }));
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    const cell = screen.getByRole('row', { name: /Google Drive/ });
    expect(cell.textContent).toContain('every backup of the last 60 days');
    expect(cell.textContent).toContain("this job's rule");
    expect(cell.textContent).toContain("the target's own rule: every backup of the last 30 days");
  });

  it("says nothing more when the job follows the target's rule", () => {
    const { jobs, draft } = page(row({}));
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    expect(screen.getByRole('row', { name: /Google Drive/ }).textContent).not.toContain("the target's own rule");
  });

  it('shows which backups stay today while the rule of the job is edited', async () => {
    vi.useFakeTimers({ now: new Date('2026-12-18T10:00:00Z'), toFake: ['Date'] });
    const { jobs, draft } = page(row({}));
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.getByText('A backup is deleted 30 days after it was taken: on Dec 18, 2026 the backups since Nov 19 stay. This job takes one backup a day: about 30 backups per database stay.')).toBeTruthy();
  });

  it('warns that a calendar rule keeps one backup of a day when the job takes several', async () => {
    vi.useFakeTimers({ now: new Date('2026-12-18T10:00:00Z'), toFake: ['Date'] });
    const { jobs, draft } = page(row({ retention: tiers(7, 5, 12), targetRetention: tiers(7, 5, 12) }), { at: '03:00, 09:00, 15:00, 21:00' });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    expect(screen.getByRole('row', { name: /Google Drive/ }).textContent).toContain(
      'newest backup of each of the last 7 days, first backup of each of the last 5 weeks, and first backup of each of the last 12 months'
    );
    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.getByRole('status').textContent).toBe('This job takes 4 backups a day; only the newest of each day stays.');
    expect(screen.getByText('newest backup of each of the last 7 days')).toBeTruthy();
    expect(screen.getByRole('row', { name: 'Last backup of each day Dec 12 to Dec 18 21:00 7 backups' })).toBeTruthy();
    expect(screen.getByRole('row', { name: 'First backup of each week Nov 16 to Dec 14 03:00 5 backups' })).toBeTruthy();
    expect(screen.getByText('24 backups per database stay, the oldest from Jan 1, 2026. All others are deleted.')).toBeTruthy();
  });

  it('keeps the newest backups of each day that the box beside the daily row asks for', async () => {
    vi.useFakeTimers({ now: new Date('2026-12-18T10:00:00Z'), toFake: ['Date'] });
    const { jobs, draft } = page(row({ retention: tiers(7, 5, 12, 2), retentionSource: 'job', targetRetention: tiers(7, 5, 12) }), { at: '03:00, 09:00, 15:00, 21:00' });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    expect(screen.getByRole('row', { name: /Google Drive/ }).textContent).toContain('newest 2 backups of each of the last 7 days, first backup of each of the last 5 weeks');
    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.getByLabelText('Backups kept of each day')).toHaveProperty('value', '2');
    expect(screen.getByText('newest 2 backups of each of the last 7 days')).toBeTruthy();
    expect(screen.getByRole('status').textContent).toBe('This job takes 4 backups a day; the newest 2 of each day stay.');
    expect(screen.getByRole('row', { name: 'Last 2 backups of each day Dec 12 to Dec 18 15:00 21:00 14 backups' })).toBeTruthy();
    expect(screen.getByText('31 backups per database stay, the oldest from Jan 1, 2026. All others are deleted.')).toBeTruthy();

    await fireEvent.input(screen.getByLabelText('Backups kept of each day'), { target: { value: '4' } });
    expect(draft.form.targets?.[0]?.retention).toMatchObject({ retentionMode: 'tiers', keepDaily: '7', keepPerDay: '4' });
  });

  it('shows no warning when the daily row keeps every backup the job takes in a day', async () => {
    vi.useFakeTimers({ now: new Date('2026-12-18T10:00:00Z'), toFake: ['Date'] });
    const { jobs, draft } = page(row({ retention: tiers(7, 0, 0, 4), retentionSource: 'job', targetRetention: tiers(7, 0, 0) }), { at: '03:00, 09:00, 15:00, 21:00' });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.queryByRole('status')).toBeNull();
    expect(screen.getByRole('row', { name: 'Last 4 backups of each day Dec 12 to Dec 18 03:00 09:00 15:00 21:00 28 backups' })).toBeTruthy();
  });

  it('starts the backups per day at one when a job switches to the calendar rule', async () => {
    const { jobs, draft } = page(row({ retention: days(30), targetRetention: days(30) }), { at: '08:00, 20:00' });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));
    await fireEvent.click(screen.getByRole('radio', { name: 'Daily, weekly, monthly' }));

    expect(draft.form.targets?.[0]?.retention).toMatchObject({ retentionMode: 'tiers', keepDaily: '7', keepPerDay: '1' });
  });

  it('counts only the weekdays a job runs on', async () => {
    vi.useFakeTimers({ now: new Date('2026-12-18T10:00:00Z'), toFake: ['Date'] });
    const { jobs, draft } = page(row({ retention: tiers(7, 0, 0), targetRetention: tiers(7, 0, 0) }), { days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'] });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.getByRole('row', { name: 'Last backup of each day Dec 14 to Dec 18 5 backups' })).toBeTruthy();
  });

  it('shows no preview for a log job, whose backups follow their full backup', async () => {
    const { jobs, draft } = page(row({}), { kind: 'log', repeat: 'every-minutes', interval: '15' });
    render(KeepBox, { props: { jobs, draft, canAdminister: true } });

    await fireEvent.click(screen.getByRole('button', { name: 'Change' }));

    expect(screen.getByLabelText('Days to keep')).toBeTruthy();
    expect(screen.queryByText(/A backup is deleted/)).toBeNull();
  });
});
