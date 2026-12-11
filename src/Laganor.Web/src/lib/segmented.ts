export function segmentedWidth(widths: readonly number[], fill: boolean): number {
  if (widths.length === 0) {
    return 0;
  }
  const content = fill ? Math.max(...widths) * widths.length : widths.reduce((sum, width) => sum + width, 0);
  return Math.ceil(content) + 2;
}

export function segmentedFits(widths: readonly number[], available: number, fill: boolean): boolean {
  return !(available > 0) || segmentedWidth(widths, fill) <= available;
}
