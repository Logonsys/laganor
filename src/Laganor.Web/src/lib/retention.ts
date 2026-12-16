import type { RetentionPolicy } from './api/types';

export type RetentionMode = 'days' | 'tiers';

export const retentionModes: readonly RetentionMode[] = ['days', 'tiers'];
export const maxKeepDays = 3650;
export const defaultKeepDays = 30;

export interface RetentionFields {
  retentionMode: RetentionMode;
  keepDays: string;
  keepLast: number;
  keepDaily: string;
  keepWeekly: string;
  keepMonthly: string;
  keepYearly: string;
}

export type TierKey = 'keepDaily' | 'keepWeekly' | 'keepMonthly' | 'keepYearly';

export const tierKeys: readonly TierKey[] = ['keepDaily', 'keepWeekly', 'keepMonthly', 'keepYearly'];

export const defaultRetention: RetentionFields = {
  retentionMode: 'days',
  keepDays: String(defaultKeepDays),
  keepLast: 1,
  keepDaily: '7',
  keepWeekly: '5',
  keepMonthly: '12',
  keepYearly: '0'
};

export type RetentionRequest = { days: number; keepLastPerUnit: number } | { keepDaily: number; keepWeekly: number; keepMonthly: number; keepYearly: number };

export type RetentionProblem = 'invalid' | 'daysRange' | 'keepsNothing';

export interface RetentionReach {
  points: number | null;
  unit: 'days' | 'weeks' | 'months' | 'years';
  count: number;
}

function whole(value: string): number | null {
  const text = value.trim();
  return /^\d{1,6}$/.test(text) ? Number(text) : null;
}

export function isTiered(policy: RetentionPolicy): boolean {
  return policy.keepDaily != null || policy.keepWeekly != null || policy.keepMonthly != null || policy.keepYearly != null;
}

export function retentionFieldsOf(policy: RetentionPolicy | null | undefined): RetentionFields {
  if (policy === null || policy === undefined) {
    return { ...defaultRetention };
  }
  if (isTiered(policy)) {
    return {
      ...defaultRetention,
      retentionMode: 'tiers',
      keepDaily: String(policy.keepDaily ?? 0),
      keepWeekly: String(policy.keepWeekly ?? 0),
      keepMonthly: String(policy.keepMonthly ?? 0),
      keepYearly: String(policy.keepYearly ?? 0)
    };
  }
  return { ...defaultRetention, retentionMode: 'days', keepDays: String(policy.days), keepLast: policy.keepLastPerUnit };
}

export function retentionRequestOf(fields: RetentionFields): RetentionRequest {
  if (fields.retentionMode === 'days') {
    return { days: whole(fields.keepDays) ?? 0, keepLastPerUnit: fields.keepLast };
  }
  return {
    keepDaily: whole(fields.keepDaily) ?? 0,
    keepWeekly: whole(fields.keepWeekly) ?? 0,
    keepMonthly: whole(fields.keepMonthly) ?? 0,
    keepYearly: whole(fields.keepYearly) ?? 0
  };
}

export function retentionProblem(fields: RetentionFields): RetentionProblem | null {
  if (fields.retentionMode === 'days') {
    const days = whole(fields.keepDays);
    if (days === null) {
      return 'invalid';
    }
    return days < 1 || days > maxKeepDays ? 'daysRange' : null;
  }
  const values = tierKeys.map((key) => whole(fields[key]));
  if (values.some((value) => value === null)) {
    return 'invalid';
  }
  return values.every((value) => value === 0) ? 'keepsNothing' : null;
}

export function retentionReach(fields: RetentionFields): RetentionReach | null {
  if (retentionProblem(fields) !== null) {
    return null;
  }
  if (fields.retentionMode === 'days') {
    return { points: null, unit: 'days', count: whole(fields.keepDays) ?? 0 };
  }
  const [daily, weekly, monthly, yearly] = tierKeys.map((key) => whole(fields[key]) ?? 0) as [number, number, number, number];
  const points = daily + weekly + monthly + yearly;
  if (yearly > 0) {
    return { points, unit: 'years', count: yearly };
  }
  if (monthly > 0) {
    return { points, unit: 'months', count: monthly };
  }
  if (weekly > 0) {
    return { points, unit: 'weeks', count: weekly };
  }
  return { points, unit: 'days', count: daily };
}

export function keepsDaysOf(fields: RetentionFields): number | null {
  if (fields.retentionMode === 'days') {
    return whole(fields.keepDays);
  }
  return whole(fields.keepDaily);
}
