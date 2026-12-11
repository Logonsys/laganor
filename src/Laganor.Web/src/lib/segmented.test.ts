import { describe, expect, it } from 'vitest';
import { segmentedFits, segmentedWidth } from './segmented';

describe('segmented choice width', () => {
  it('needs the widest label times the count when the segments are equal', () => {
    expect(segmentedWidth([80, 120, 60], true)).toBe(362);
    expect(segmentedWidth([80, 120, 60], false)).toBe(262);
    expect(segmentedWidth([], true)).toBe(0);
  });

  it('stacks only when the labels do not fit', () => {
    expect(segmentedFits([100, 100], 202, true)).toBe(true);
    expect(segmentedFits([100, 100], 201, true)).toBe(false);
    expect(segmentedFits([150, 50], 210, false)).toBe(true);
    expect(segmentedFits([150, 50], 210, true)).toBe(false);
  });

  it('does not stack before the layout has a width', () => {
    expect(segmentedFits([500], 0, true)).toBe(true);
    expect(segmentedFits([500], Number.NaN, true)).toBe(true);
  });
});
