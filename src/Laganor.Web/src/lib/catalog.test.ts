import { describe, expect, it } from 'vitest';
import type { Artifact, ArtifactCopy } from './api/types';
import { artifactCondition, catalogCsv, copyDestinations, catalogProblems, catalogQuery, emptyCatalogFilters, lockedUntil, readColumns, storedBytes } from './catalog';

const copy = (state: ArtifactCopy['state'], overrides: Partial<ArtifactCopy> = {}): ArtifactCopy => ({ targetId: 'nas', state, ciphertextSize: 100, ...overrides }) as ArtifactCopy;
const now = new Date('2026-12-03T12:00:00Z');

describe('catalog filters', () => {
  it('asks the server only for what is filtered', () => {
    expect(catalogQuery('erp', { ...emptyCatalogFilters, taken: 'all' }, now)).toEqual({ sourceId: 'erp' });
    expect(catalogQuery('erp', { unit: 'Billing', kind: 'log', taken: '7', from: '', to: '', target: 'nas', state: 'failed' }, now)).toEqual({
      sourceId: 'erp',
      unit: 'Billing',
      backupKind: 'log',
      targetId: 'nas',
      state: 'failed',
      from: '2026-11-26T12:00:00.000Z'
    });
    expect(catalogQuery('erp', { ...emptyCatalogFilters, taken: 'between', from: '2026-11-01', to: '2026-11-30' }, now)).toEqual({
      sourceId: 'erp',
      from: '2026-11-01T00:00:00.000Z',
      to: '2026-12-01T00:00:00.000Z'
    });
  });

  it('checks the two dates only when a range is chosen', () => {
    expect(catalogProblems({ ...emptyCatalogFilters, from: 'x' })).toEqual([]);
    expect(catalogProblems({ ...emptyCatalogFilters, taken: 'between', from: 'x', to: '2026-11-30' })).toEqual(['from']);
    expect(catalogProblems({ ...emptyCatalogFilters, taken: 'between', from: '2026-12-02', to: '2026-12-01' })).toEqual(['range']);
  });
});

describe('catalog rows', () => {
  it('describes a backup by the worst state of its copies', () => {
    expect(artifactCondition([copy('committed'), copy('committed')])).toBe('stored');
    expect(artifactCondition([copy('committed'), copy('failed')])).toBe('partly');
    expect(artifactCondition([copy('committed'), copy('missing')])).toBe('missing');
    expect(artifactCondition([copy('failed')])).toBe('failed');
    expect(artifactCondition([copy('deleted')])).toBe('deleted');
    expect(artifactCondition([copy('uploading')])).toBe('uploading');
    expect(artifactCondition([])).toBe('failed');
  });

  it('reports the stored size and the latest lock of the stored copies', () => {
    expect(storedBytes([copy('committed', { ciphertextSize: 120 }), copy('failed', { ciphertextSize: 900 })])).toBe(120);
    expect(storedBytes([copy('failed')])).toBeNull();
    expect(lockedUntil([copy('committed', { retainUntilUtc: '2026-12-30T00:00:00Z' }), copy('committed', { retainUntilUtc: '2026-12-01T00:00:00Z' })], now)).toBe('2026-12-30T00:00:00Z');
    expect(lockedUntil([copy('committed', { retainUntilUtc: '2026-12-01T00:00:00Z' })], now)).toBeNull();
  });

  it('offers only targets that are switched on and do not hold the backup yet', () => {
    const targets = [
      { id: 'nas', name: 'NAS', enabled: true },
      { id: 'azure', name: 'Azure', enabled: true },
      { id: 'tape', name: 'Tape', enabled: false },
      { id: 'cold', name: 'Cold', enabled: true },
      { id: 'busy', name: 'Busy', enabled: true }
    ];
    const copies = [copy('committed'), copy('failed', { targetId: 'azure' }), copy('deleted', { targetId: 'cold' }), copy('uploading', { targetId: 'busy' })];
    expect(copyDestinations(copies, targets)).toEqual([
      { id: 'azure', name: 'Azure' },
      { id: 'cold', name: 'Cold' }
    ]);
    expect(copyDestinations([copy('committed')], [targets[0]!])).toEqual([]);
  });

  it('keeps the fixed columns and falls back to the defaults for an unusable choice', () => {
    expect(readColumns('kind,key')).toEqual(['taken', 'unit', 'kind', 'key']);
    expect(readColumns(null)).toContain('state');
    expect(readColumns('nonsense')).toContain('state');
  });

  it('writes the filtered rows as CSV', () => {
    const artifact = {
      id: 'a1',
      unit: 'Billing',
      backupKind: 'full',
      startedUtc: '2026-11-30T00:00:02Z',
      finishedUtc: '2026-11-30T01:38:41Z',
      plaintextSize: 409,
      plaintextSha256: 'ABC',
      keyId: '3c16',
      copies: [copy('committed', { targetId: 'azure', ciphertextSize: 96 }), copy('failed')]
    } as Artifact;

    expect(catalogCsv([artifact]).split('\r\n')[1]).toBe('a1,2026-11-30 00:00:02Z,2026-11-30 01:38:41Z,Billing,full,409,96,partly,azure:committed nas:failed,3c16,ABC');
  });
});
