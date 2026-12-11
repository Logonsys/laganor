import { describe, expect, it } from 'vitest';
import type { PreflightCheck } from './api/types';
import { checkRunSummary, checkVerdict, orderedChecks, summaryTone } from './checkVerdict';

function check(kind: string, status: PreflightCheck['status']): PreflightCheck {
  return { kind, status, finding: kind + '.finding', name: kind, detail: '', fix: null } as unknown as PreflightCheck;
}

const connection = check('connection', 'ok');
const encryption = check('encryption', 'warning');
const databases = check('databases', 'error');
const space = check('space', 'skipped');
const version = check('version', 'ok');

describe('check verdict', () => {
  it('blocks while any check failed and lists the problems first, then what waits for an acknowledgement', () => {
    const verdict = checkVerdict([connection, encryption, databases, space, version], true, () => false);

    expect(verdict.kind).toBe('blocked');
    expect(verdict.tone).toBe('bad');
    expect(verdict.problems.map((item) => item.kind)).toEqual(['databases']);
    expect(orderedChecks(verdict).map((item) => item.kind)).toEqual(['databases', 'encryption', 'space']);
    expect(verdict.passed.map((item) => item.kind)).toEqual(['connection', 'version']);
  });

  it('asks only for the acknowledgements that are still missing', () => {
    const verdict = checkVerdict([connection, encryption, space], true, (item) => item.kind === 'space');

    expect(verdict.kind).toBe('acknowledge');
    expect(verdict.pending.map((item) => item.kind)).toEqual(['encryption']);
    expect(orderedChecks(verdict).map((item) => item.kind)).toEqual(['encryption', 'space']);
  });

  it('is ready when everything passed or was acknowledged and says so only for current results', () => {
    expect(checkVerdict([connection, encryption], true, () => true).kind).toBe('ready');
    expect(checkVerdict([connection, version], true, () => false).tone).toBe('none');
    expect(checkVerdict([connection, version], false, () => false).kind).toBe('outdated');
  });

  it('reads the summary of a finished check run for the task list', () => {
    expect(checkRunSummary({ ready: false, errors: 1, warnings: 2, checks: [] })).toEqual({ errors: 1, warnings: 2 });
    expect(checkRunSummary({ runId: 4 })).toBeNull();
    expect(checkRunSummary(null)).toBeNull();
    expect(summaryTone({ errors: 1, warnings: 0 })).toBe('bad');
    expect(summaryTone({ errors: 0, warnings: 1 })).toBe('warn');
    expect(summaryTone({ errors: 0, warnings: 0 })).toBe('calm');
  });
});
