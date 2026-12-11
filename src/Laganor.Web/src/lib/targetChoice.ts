import type { StorageTarget } from './api/types';

export type TargetScope = 'all' | 'picked';

export function targetChoiceProblem(scope: TargetScope, picked: readonly string[], targets: readonly Pick<StorageTarget, 'id' | 'enabled'>[]): string | null {
  if (scope === 'all') {
    return null;
  }
  const chosen = targets.filter((target) => picked.includes(target.id));
  if (chosen.length === 0) {
    return 'targets.problem.nonePicked';
  }
  return chosen.some((target) => target.enabled) ? null : 'targets.problem.pickedDisabled';
}
