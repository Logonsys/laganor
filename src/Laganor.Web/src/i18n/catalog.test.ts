import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';
import en from './en.json';
import tr from './tr.json';

const sourceRoot = join(__dirname, '..');

function sourceFiles(directory: string): string[] {
  return readdirSync(directory).flatMap((name) => {
    const path = join(directory, name);
    if (statSync(path).isDirectory()) {
      return sourceFiles(path);
    }
    return /\.(ts|svelte)$/.test(name) && !name.endsWith('.test.ts') ? [path] : [];
  });
}

const files = sourceFiles(sourceRoot).map((path) => ({ path: relative(sourceRoot, path), text: readFileSync(path, 'utf8') }));
const literals = new Set(
  files.flatMap(({ text }) => [
    ...[...text.matchAll(/['`]([a-zA-Z][a-zA-Z0-9]*(?:\.[a-zA-Z0-9-]+)+)['`]/g)].map((match) => match[1] ?? ''),
    ...[...text.matchAll(/['`]([a-zA-Z][a-zA-Z0-9]*(?:\.[a-zA-Z0-9-]+)*\.)(?:\$\{|['`])/g)].map((match) => match[1] ?? '')
  ])
);
const directCalls = files.flatMap(({ path, text }) =>
  [...text.matchAll(/\b(t|plural|has)\(\s*'([^']+)'/g)].map((match) => ({ path, kind: match[1] ?? '', key: match[2] ?? '' }))
);
const placeholders = (value: string): string[] => [...value.matchAll(/\{(\w+)\}/g)].map((match) => match[1] ?? '').sort();

describe('message catalogs', () => {
  it('have identical key sets', () => {
    expect(Object.keys(tr).sort()).toEqual(Object.keys(en).sort());
  });

  it('have no empty messages and the same placeholders in both languages', () => {
    for (const [key, value] of Object.entries(en)) {
      const turkish = (tr as Record<string, string>)[key] ?? '';
      expect(value.trim(), key).not.toBe('');
      expect(turkish.trim(), key).not.toBe('');
      expect(placeholders(turkish), key).toEqual(placeholders(value));
    }
  });

  it('keep the English catalog ASCII only', () => {
    expect(readFileSync(join(__dirname, 'en.json'), 'utf8')).toMatch(/^[\x09\x0a\x0d\x20-\x7e]*$/);
  });

  it('write Turkish with Turkish letters', () => {
    const text = Object.values(tr).join(' ');
    for (const letter of ['\u00e7', '\u011f', '\u0131', '\u00f6', '\u015f', '\u00fc', '\u0130']) {
      expect(text).toContain(letter);
    }
  });

  it('contain every key the source asks for', () => {
    const missing = directCalls
      .filter(({ kind }) => kind !== 'has')
      .flatMap(({ path, kind, key }) => (kind === 'plural' ? [`${key}.one`, `${key}.other`] : [key]).map((name) => ({ path, name })))
      .filter(({ name }) => !(name in en));
    expect(missing).toEqual([]);
  });

  it('contain no key the source never uses', () => {
    const used = (key: string): boolean =>
      [...literals].some((literal) => literal === key || (literal.endsWith('.') ? key.startsWith(literal) : key.startsWith(`${literal}.`)));
    expect(Object.keys(en).filter((key) => !used(key))).toEqual([]);
  });
});
