import { describe, expect, it } from 'vitest';
import type { Overview, OverviewStatistics } from './api/types';
import { dayBars, daysUntil, firstSteps, percent, sourceRate, withinTarget } from './overview';

const source = (id: string, enabled = true) => ({ id, name: id.toUpperCase(), enabled }) as Overview['sources'][number];
const warning = (code: string, subject: string | null) => ({ code, severity: 'warning', message: '', subject }) as Overview['warnings'][number];

describe('overview figures', () => {
  it('counts enabled sources without a late or failed backup as within target', () => {
    const result = withinTarget({
      sources: [source('erp'), source('crm'), source('shop'), source('old', false)],
      warnings: [
        warning('overview.job-no-recent-success', 'crm/nightly-full'),
        warning('overview.last-run-failed', 'shop'),
        warning('overview.job-start-missed', 'shop/hourly-log'),
        warning('overview.last-run-failed', 'old'),
        warning('overview.copies-missing', 'nas'),
        warning('overview.escrow-unconfirmed', null)
      ]
    });

    expect(result).toEqual({ total: 3, within: 1, behind: ['CRM', 'SHOP'] });
  });

  it('gives a rate only when there is something to divide by', () => {
    expect(percent(312, 319)).toBe(97.8);
    expect(percent(0, 0)).toBeNull();
  });

  it('scales the bars of the run chart to the busiest day', () => {
    const bars = dayBars([
      { day: '2026-12-01', runs: 0, failed: 0 },
      { day: '2026-12-02', runs: 10, failed: 5 },
      { day: '2026-12-03', runs: 40, failed: 1 }
    ] as OverviewStatistics['days']);

    expect(bars.map((bar) => [bar.height, bar.failedHeight])).toEqual([
      [0, 0],
      [25, 13],
      [100, 3]
    ]);
  });

  it('finds the run rate of a source or says there is none', () => {
    const statistics = { sources: [{ sourceId: 'erp', runs: 8, succeeded: 7 }] } as Pick<OverviewStatistics, 'sources'>;
    expect(sourceRate(statistics, 'erp')).toEqual({ runs: 8, succeeded: 7 });
    expect(sourceRate(statistics, 'crm')).toBeNull();
  });

  it('counts whole days until a date', () => {
    const now = new Date('2026-12-03T12:00:00Z');
    expect(daysUntil('2027-03-14T00:00:00Z', now)).toBe(100);
    expect(daysUntil('2026-12-01T00:00:00Z', now)).toBe(-3);
    expect(daysUntil(null, now)).toBeNull();
  });
});

describe('first steps', () => {
  it('start with the storage target, then the source, then a job', () => {
    expect(firstSteps(0, [])).toEqual({
      steps: [
        { key: 'target', done: false },
        { key: 'source', done: false },
        { key: 'job', done: false }
      ],
      sourceWithoutJob: null
    });
  });

  it('point at the first source that has no job until one source has a job', () => {
    const open = firstSteps(1, [
      { id: 'erp', name: 'ERP', jobCount: 0 },
      { id: 'crm', name: 'CRM' }
    ]);
    const done = firstSteps(1, [
      { id: 'erp', name: 'ERP', jobCount: 2 },
      { id: 'crm', name: 'CRM', jobCount: 0 }
    ]);

    expect(open.steps.map((step) => step.done)).toEqual([true, true, false]);
    expect(open.sourceWithoutJob).toEqual({ id: 'erp', name: 'ERP' });
    expect(done.steps.every((step) => step.done)).toBe(true);
    expect(done.sourceWithoutJob).toEqual({ id: 'crm', name: 'CRM' });
  });
});
