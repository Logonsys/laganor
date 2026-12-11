import { describe, expect, it } from 'vitest';
import { directWriteBlocker, directWriteCandidates, directWriteRisks } from './directWrite';

const targets = [
  { id: 'disk', name: 'Disk', enabled: true, databaseServerCanWrite: false },
  { id: 'minio', name: 'MinIO', enabled: true, databaseServerCanWrite: true },
  { id: 'old', name: 'Old S3', enabled: false, databaseServerCanWrite: true },
  { id: 'locked', name: 'Locked S3', enabled: true, databaseServerCanWrite: false },
  { id: 'aws', name: 'AWS', enabled: true, databaseServerCanWrite: true }
];

describe('direct write', () => {
  it('offers only enabled targets the database server can write to that the source uses', () => {
    expect(directWriteCandidates({ storageTargets: [] }, targets).map((target) => target.id)).toEqual(['minio', 'aws']);
    expect(directWriteCandidates({ storageTargets: ['disk', 'aws', 'old', 'locked'] }, targets).map((target) => target.id)).toEqual(['aws']);
  });

  it('turns on only after every risk is accepted, a target is chosen and the exact source name is typed', () => {
    const all = [...directWriteRisks];
    expect(directWriteBlocker(all.slice(1), 'aws', 'ERP', 'ERP', false)).toBe('risks');
    expect(directWriteBlocker(all, '', 'ERP', 'ERP', false)).toBe('target');
    expect(directWriteBlocker(all, 'aws', 'erp', 'ERP', false)).toBe('confirmation');
    expect(directWriteBlocker(all, 'aws', 'ERP ', 'ERP', false)).toBe('confirmation');
    expect(directWriteBlocker(all, 'aws', 'ERP', 'ERP', true)).toBe('busy');
    expect(directWriteBlocker(all, 'aws', 'ERP', 'ERP', false)).toBeNull();
  });
});
