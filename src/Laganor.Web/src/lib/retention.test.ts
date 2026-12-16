import { describe, expect, it } from 'vitest';
import { defaultRetention, keepsDaysOf, retentionFieldsOf, retentionProblem, retentionReach, retentionRequestOf } from './retention';

describe('retention rule', () => {
  it('keeps every backup of the last 30 days for a new target', () => {
    expect(retentionRequestOf(defaultRetention)).toEqual({ days: 30, keepLastPerUnit: 1 });
    expect(retentionReach(defaultRetention)).toEqual({ points: null, unit: 'days', count: 30 });
  });

  it('reads a stored day rule and tiers back into the form', () => {
    expect(retentionFieldsOf({ days: 14, keepLastPerUnit: 7, keepDaily: null, keepWeekly: null, keepMonthly: null, keepYearly: null })).toMatchObject({ retentionMode: 'days', keepDays: '14', keepLast: 7 });
    expect(retentionFieldsOf({ days: 0, keepLastPerUnit: 0, keepDaily: 7, keepWeekly: 5, keepMonthly: 12, keepYearly: null })).toMatchObject({ retentionMode: 'tiers', keepDaily: '7', keepWeekly: '5', keepMonthly: '12', keepYearly: '0' });
    expect(retentionFieldsOf(null)).toEqual(defaultRetention);
  });

  it('sends the tiers or the day rule, keeping the stored minimum of a day rule', () => {
    expect(retentionRequestOf({ ...defaultRetention, retentionMode: 'tiers' })).toEqual({ keepDaily: 7, keepWeekly: 5, keepMonthly: 12, keepYearly: 0 });
    expect(retentionRequestOf({ ...defaultRetention, keepDays: '14', keepLast: 7 })).toEqual({ days: 14, keepLastPerUnit: 7 });
  });

  it('names what is wrong', () => {
    expect(retentionProblem({ ...defaultRetention, keepDays: 'x' })).toBe('invalid');
    expect(retentionProblem({ ...defaultRetention, keepDays: '0' })).toBe('daysRange');
    expect(retentionProblem({ ...defaultRetention, keepDays: '3651' })).toBe('daysRange');
    expect(retentionProblem({ ...defaultRetention, retentionMode: 'tiers', keepDaily: '0', keepWeekly: '0', keepMonthly: '0' })).toBe('keepsNothing');
    expect(retentionProblem({ ...defaultRetention, retentionMode: 'tiers', keepWeekly: '-1' })).toBe('invalid');
    expect(retentionProblem(defaultRetention)).toBeNull();
  });

  it('tells how far back the tiers reach and how many points they keep at most', () => {
    expect(retentionReach({ ...defaultRetention, retentionMode: 'tiers' })).toEqual({ points: 24, unit: 'months', count: 12 });
    expect(retentionReach({ ...defaultRetention, retentionMode: 'tiers', keepMonthly: '0', keepWeekly: '0' })).toEqual({ points: 7, unit: 'days', count: 7 });
    expect(keepsDaysOf({ ...defaultRetention, retentionMode: 'tiers' })).toBe(7);
    expect(keepsDaysOf(defaultRetention)).toBe(30);
  });
});
