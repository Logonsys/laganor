import { describe, expect, it } from 'vitest';
import type { AuditRecord } from './api/types';
import { auditQuery, emptyFilters, filterProblems, isFiltered, parseBound, targetText, toCsv } from './audit';

const record = (overrides: Partial<AuditRecord>): AuditRecord =>
  ({
    sequence: 7,
    occurredUtc: '2026-12-03T10:15:30Z',
    actorId: 'u1',
    actorName: 'admin',
    action: 'source.updated',
    targetType: 'source',
    targetId: 'erp',
    outcome: 'success',
    detail: null,
    sourceAddress: '10.0.0.7',
    ...overrides
  }) as AuditRecord;

describe('audit filters', () => {
  it('reads a day as the whole day and a time as that moment', () => {
    expect(parseBound('2026-12-03', false)).toEqual(new Date('2026-12-03T00:00:00Z'));
    expect(parseBound('2026-12-03', true)).toEqual(new Date('2026-12-04T00:00:00Z'));
    expect(parseBound('2026-12-03 09:15', true)).toEqual(new Date('2026-12-03T09:15:00Z'));
    expect(parseBound('', false)).toBeNull();
    expect(parseBound('3 December', false)).toBe('invalid');
    expect(parseBound('2026-02-30', false)).toBe('invalid');
  });

  it('names the fields that cannot be used', () => {
    expect(filterProblems({ ...emptyFilters, from: 'x', to: 'y' })).toEqual(['from', 'to']);
    expect(filterProblems({ ...emptyFilters, from: '2026-12-04', to: '2026-12-03' })).toEqual(['range']);
    expect(filterProblems({ ...emptyFilters, from: '2026-12-03', to: '2026-12-03' })).toEqual([]);
  });

  it('sends only the filters that are set', () => {
    expect(auditQuery(emptyFilters)).toEqual({});
    expect(isFiltered(emptyFilters)).toBe(false);
    expect(auditQuery({ from: '2026-12-01', to: '2026-12-03', actor: ' admin ', area: 'key.', outcome: 'denied', targetId: ' erp ' })).toEqual({
      from: '2026-12-01T00:00:00.000Z',
      to: '2026-12-04T00:00:00.000Z',
      actor: 'admin',
      action: 'key.',
      outcome: 'denied',
      targetId: 'erp'
    });
  });
});

describe('audit records', () => {
  it('describes the target with its type and id', () => {
    expect(targetText(record({}))).toBe('source erp');
    expect(targetText(record({ targetId: null }))).toBe('source');
    expect(targetText(record({ targetType: 'user', targetId: 'u7' }), new Map([['u7', 'olga']]))).toBe('user olga');
    expect(targetText(record({ targetType: 'user', targetId: 'gone' }), new Map([['u7', 'olga']]))).toBe('user gone');
    expect(targetText(record({ targetType: null, targetId: null }))).toBe('');
  });

  it('writes records as CSV that a spreadsheet cannot run', () => {
    const csv = toCsv([record({ detail: { name: 'a "quoted", value' } as never }), record({ sequence: 8, actorName: '=cmd()', targetId: 'two\nlines' })]);
    const lines = csv.split('\r\n');

    expect(lines[0]).toBe('sequence,occurredUtc,actor,sourceAddress,action,targetType,targetId,outcome,detail');
    expect(lines[1]).toBe('7,2026-12-03 10:15:30Z,admin,10.0.0.7,source.updated,source,erp,success,"{""name"":""a \\""quoted\\"", value""}"');
    expect(csv).toContain("8,2026-12-03 10:15:30Z,'=cmd(),10.0.0.7,source.updated,source,\"two\nlines\",success,");
    expect(csv.endsWith('\r\n')).toBe(true);
  });
});
