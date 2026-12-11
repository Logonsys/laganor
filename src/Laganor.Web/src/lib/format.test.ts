import { describe, expect, it } from 'vitest';
import { formatBytes, formatClock, formatDuration, formatUtc, formatUtcTime, secondsBetween } from './format';
import { progressText, readProgress } from './progress.svelte';

const days = (count: number): string => `${count} d`;

describe('formatting', () => {
  it('shows timestamps in UTC', () => {
    expect(formatUtc('2026-12-01T16:28:11+02:00')).toBe('2026-12-01 14:28:11Z');
    expect(formatUtc(null)).toBe('');
    expect(formatUtc('not a date')).toBe('');
    expect(formatUtcTime('2026-12-01T14:30:00Z')).toBe('14:30:00');
    expect(formatClock(new Date(Date.UTC(2026, 11, 1, 14, 32, 7)))).toBe('2026-12-01 14:32:07 UTC');
  });

  it('shows sizes in binary units for the UI language', () => {
    expect(formatBytes(0, 'en')).toBe('0\u00a0B');
    expect(formatBytes(1023, 'en')).toBe('1,023\u00a0B');
    expect(formatBytes(1536, 'en')).toBe('1.5\u00a0KiB');
    expect(formatBytes(1536, 'tr')).toBe('1,5\u00a0KiB');
    expect(formatBytes(2_638_827_906_662, 'en')).toBe('2.4\u00a0TiB');
    expect(formatBytes(150 * 1024 * 1024, 'en')).toBe('150\u00a0MiB');
    expect(formatBytes(-1, 'en')).toBe('');
  });

  it('shows durations as a clock with days', () => {
    expect(formatDuration(127, days)).toBe('00:02:07');
    expect(formatDuration(90061, days)).toBe('1 d 01:01:01');
    expect(formatDuration(-5, days)).toBe('');
    expect(secondsBetween('2026-12-01T14:30:00Z', '2026-12-01T14:32:07Z')).toBe(127);
    expect(secondsBetween(null, '2026-12-01T14:32:07Z')).toBeNull();
  });
});

describe('operation progress', () => {
  const t = (key: string, params?: Record<string, string | number>): string =>
    params === undefined ? key : `${key}${JSON.stringify(params)}`;

  it('reads backup progress events', () => {
    const progress = readProgress('backup', {
      id: 4,
      type: 'progress',
      occurredUtc: '2026-12-01T14:30:00Z',
      data: { phase: 'uploading', unit: 'Sales', index: 2, total: 6, percent: 62, sizeBytes: 10, transferredBytes: 6, code: 'none' }
    });
    expect(progress).toEqual({ percent: 62, phase: 'uploading', unit: 'Sales', index: 2, total: 6 });
  });

  it('reads restore progress events', () => {
    expect(readProgress('restore', { data: { phase: 'downloading', completed: 25, total: 100 } })).toEqual({
      percent: 25,
      phase: 'downloading',
      unit: null,
      index: null,
      total: null
    });
    expect(readProgress('sweep', { data: {} })).toBeNull();
    expect(readProgress('backup', 'nonsense')).toBeNull();
  });

  it('describes progress with localized phases', () => {
    expect(progressText('backup', null, t)).toBe('operation.state.running');
    const text = progressText('backup', { percent: 62, phase: 'uploading', unit: 'Sales', index: null, total: null }, t);
    expect(text).toBe('progress.percent{"percent":62,"text":"progress.unit{\\"phase\\":\\"phase.backup.uploading\\",\\"unit\\":\\"Sales\\"}"}');
    expect(progressText('restore', { percent: null, phase: 'restoring', unit: null, index: null, total: null }, t)).toBe('phase.restore.restoring');
  });
});
