import type { OverviewWarning, Updates } from './api/types';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export type UpdateTone = 'none' | 'warn' | 'bad';

export function updateState(status: Updates, t: Translate): { text: string; tone: UpdateTone } {
  const version = status.latestVersion ?? '';
  switch (status.state) {
    case 'current':
      return { text: t('updates.state.current'), tone: 'none' };
    case 'available':
      return status.security ? { text: t('updates.state.security', { version }), tone: 'bad' } : { text: t('updates.state.available', { version }), tone: 'warn' };
    case 'disabled':
      return { text: t(status.error === 'updates.no-key' ? 'updates.state.noKey' : 'updates.state.disabled'), tone: 'none' };
    case 'unreachable':
      return { text: t('updates.state.unreachable'), tone: 'warn' };
    case 'invalid':
      return { text: t('updates.state.invalid'), tone: 'bad' };
    case 'unchecked':
      return { text: t('updates.state.unchecked'), tone: 'none' };
    default:
      return { text: status.state, tone: 'none' };
  }
}

export function updateHowTo(runMode: string | null, t: Translate): string {
  switch (runMode) {
    case 'WindowsService':
      return t('updates.how.windows');
    case 'Systemd':
      return t('updates.how.linux');
    default:
      return t('updates.how.container');
  }
}

export function announcedUpdate(warnings: readonly OverviewWarning[]): { version: string; security: boolean } | null {
  const warning = warnings.find((w) => w.code === 'overview.security-update-available' || w.code === 'overview.update-available');
  return warning === undefined ? null : { version: warning.subject ?? '', security: warning.code === 'overview.security-update-available' };
}
