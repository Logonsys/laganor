import { describe, expect, it } from 'vitest';
import { defaultRetention } from './retention';
import { calendarToday, daysPreview, keptByDays, tierPreview } from './retentionPreview';

const day = (text: string): Date => new Date(`${text}T00:00:00Z`);
const friday = day('2026-12-18');

describe('retention preview', () => {
  it('lists the days, Mondays, firsts of the month and New Year days that stay, counting a day once', () => {
    const preview = tierPreview({ ...defaultRetention, retentionMode: 'tiers' }, friday);

    expect(preview?.rows).toEqual([
      { key: 'keepDaily', count: 7, first: day('2026-12-12'), last: day('2026-12-18') },
      { key: 'keepWeekly', count: 5, first: day('2026-11-16'), last: day('2026-12-14') },
      { key: 'keepMonthly', count: 12, first: day('2026-01-01'), last: day('2026-12-01') }
    ]);
    expect(preview?.total).toBe(23);
    expect(preview?.oldest).toEqual(day('2026-01-01'));
  });

  it('counts the first and the last backup of a day apart when a job runs several times a day', () => {
    const fields = { ...defaultRetention, retentionMode: 'tiers' as const };

    expect(tierPreview(fields, friday, undefined, 1)?.total).toBe(23);
    expect(tierPreview(fields, friday, undefined, 5)?.total).toBe(24);
  });

  it('keeps the newest backups of each day up to the number per day, never more than the job takes', () => {
    const preview = tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepPerDay: '3' }, friday, undefined, 5);

    expect(preview?.rows.map((row) => row.count)).toEqual([21, 5, 12]);
    expect(preview?.total).toBe(38);
    expect(tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepPerDay: '9', keepWeekly: '0', keepMonthly: '0' }, friday, undefined, 5)?.total).toBe(35);
  });

  it('keeps only the weekdays a job runs on and the first of them in each week and month', () => {
    const preview = tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepWeekly: '2', keepMonthly: '2' }, friday, ['tuesday', 'thursday']);

    expect(preview?.rows).toEqual([
      { key: 'keepDaily', count: 2, first: day('2026-12-15'), last: day('2026-12-17') },
      { key: 'keepWeekly', count: 2, first: day('2026-12-08'), last: day('2026-12-15') },
      { key: 'keepMonthly', count: 2, first: day('2026-11-03'), last: day('2026-12-01') }
    ]);
  });

  it('estimates how many backups a day rule keeps for a schedule', () => {
    expect(keptByDays(30, { perDay: 4, days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'] })).toBe(120);
    expect(keptByDays(28, { perDay: 1, days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'] })).toBe(20);
  });

  it('reaches back across years and leaves out rows set to zero', () => {
    const preview = tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepDaily: '0', keepWeekly: '0', keepMonthly: '3', keepYearly: '3' }, day('2026-02-10'));

    expect(preview?.rows).toEqual([
      { key: 'keepMonthly', count: 3, first: day('2025-12-01'), last: day('2026-02-01') },
      { key: 'keepYearly', count: 3, first: day('2024-01-01'), last: day('2026-01-01') }
    ]);
    expect(preview?.total).toBe(5);
  });

  it('counts a Monday as the first backup of its week', () => {
    expect(tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepDaily: '0', keepWeekly: '2', keepMonthly: '0' }, day('2026-12-14'))?.rows[0]).toEqual({
      key: 'keepWeekly',
      count: 2,
      first: day('2026-12-07'),
      last: day('2026-12-14')
    });
  });

  it('gives the first day whose backups a day rule still keeps', () => {
    expect(daysPreview(defaultRetention, friday)).toEqual({ count: 30, first: day('2026-11-19'), last: friday });
    expect(daysPreview({ ...defaultRetention, keepDays: '1' }, friday)).toEqual({ count: 1, first: friday, last: friday });
  });

  it('shows nothing for a rule that is not valid or of the other kind', () => {
    expect(daysPreview({ ...defaultRetention, keepDays: '0' }, friday)).toBeNull();
    expect(daysPreview({ ...defaultRetention, retentionMode: 'tiers' }, friday)).toBeNull();
    expect(tierPreview(defaultRetention, friday)).toBeNull();
    expect(tierPreview({ ...defaultRetention, retentionMode: 'tiers', keepDaily: '0', keepWeekly: '0', keepMonthly: '0' }, friday)).toBeNull();
  });

  it('takes today from the time zone of the schedule', () => {
    const lateEvening = new Date('2026-12-18T22:30:00Z');

    expect(calendarToday('UTC', lateEvening)).toEqual(day('2026-12-18'));
    expect(calendarToday('Europe/Istanbul', lateEvening)).toEqual(day('2026-12-19'));
  });
});
