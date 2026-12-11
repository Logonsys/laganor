import { getContext, setContext } from 'svelte';
import type { ShellData } from './data.svelte';

const shellKey = Symbol('shell');

export function provideShell(data: ShellData): void {
  setContext(shellKey, data);
}

export function useShell(): ShellData {
  const data = getContext<ShellData | undefined>(shellKey);
  if (data === undefined) {
    throw new Error('The shell data is not available outside the shell.');
  }
  return data;
}

export function findShell(): ShellData | null {
  return getContext<ShellData | undefined>(shellKey) ?? null;
}
