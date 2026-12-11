import type { SystemInfo } from './api/types';

export function joinPath(directory: string, name: string, windows: boolean): string {
  const separator = windows ? '\\' : '/';
  const trimmed = (windows ? directory.replaceAll('/', '\\') : directory).replace(windows ? /\\+$/ : /\/+$/, '');
  return `${trimmed}${separator}${name}`;
}

export function stagingDefault(system: Pick<SystemInfo, 'operatingSystem' | 'dataDirectory'> | null, identifier: string): string {
  if (system === null || identifier === '') {
    return '';
  }
  return joinPath(system.dataDirectory.staging.path, identifier, system.operatingSystem === 'windows');
}
