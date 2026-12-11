import type { OverviewWarning, Severity, SourceOverview } from './api/types';

export type Tone = 'none' | 'calm' | 'run' | 'warn' | 'bad';
export type SubjectKind = 'source' | 'target' | 'key';

const subjectKinds: Record<string, SubjectKind> = {
  'overview.source-never-succeeded': 'source',
  'overview.source-direct-write': 'source',
  'overview.last-run-failed': 'source',
  'overview.copies-failed': 'target',
  'overview.copies-missing': 'target',
  'overview.escrow-unconfirmed': 'key',
  'overview.escrow-confirmation-due': 'key'
};

const order: Record<Tone, number> = { none: 0, calm: 1, warn: 2, run: 3, bad: 4 };

export function subjectKindOf(code: string): SubjectKind | null {
  return subjectKinds[code] ?? null;
}

export function severityTone(severity: Severity): Tone {
  switch (severity) {
    case 'error':
      return 'bad';
    case 'warning':
      return 'warn';
    default:
      return 'none';
  }
}

export function worst(tones: readonly Tone[], fallback: Tone): Tone {
  return tones.reduce<Tone>((current, tone) => (order[tone] > order[current] ? tone : current), fallback);
}

export function warningsFor(kind: SubjectKind, id: string, warnings: readonly OverviewWarning[]): OverviewWarning[] {
  return warnings.filter((warning) => warning.subject === id && subjectKindOf(warning.code) === kind);
}

export function sourceTone(id: string, overview: SourceOverview | undefined, warnings: readonly OverviewWarning[]): Tone {
  const tones = warningsFor('source', id, warnings).map((warning) => severityTone(warning.severity));
  if (overview?.running) {
    tones.push('run');
  }
  return worst(tones, 'calm');
}

export function targetTone(id: string, warnings: readonly OverviewWarning[]): Tone {
  return worst(
    warningsFor('target', id, warnings).map((warning) => severityTone(warning.severity)),
    'calm'
  );
}

export function keyTone(id: string, active: boolean, warnings: readonly OverviewWarning[]): Tone {
  return worst(
    warningsFor('key', id, warnings).map((warning) => severityTone(warning.severity)),
    active ? 'calm' : 'none'
  );
}

export function isSignal(tone: Tone): boolean {
  return tone === 'run' || tone === 'warn' || tone === 'bad';
}
