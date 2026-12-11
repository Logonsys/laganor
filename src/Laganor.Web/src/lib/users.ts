import type { ApiToken, Role, SecuritySettings, Session, SignInRulesImpact, User } from './api/types';
import { formatUtcDay, formatUtcMinute } from './format';
import type { Kit, Sentence } from './keys';

export const roles: readonly Role[] = ['viewer', 'operator', 'administrator'];

const rank: Record<Role, number> = { viewer: 1, operator: 2, administrator: 3 };

export function roleIncludes(granted: Role, required: Role): boolean {
  return rank[granted] >= rank[required];
}

export function isLocked(user: User, now: Date): boolean {
  return user.lockedOutUntilUtc != null && new Date(user.lockedOutUntilUtc).getTime() > now.getTime();
}

export function userState(user: User, now: Date, kit: Kit): Sentence {
  if (!user.enabled) {
    return { text: kit.t('users.state.disabled'), tone: 'none' };
  }
  if (isLocked(user, now)) {
    return { text: kit.plural('users.state.locked', user.failedSignInCount, { time: formatUtcMinute(user.lockedOutUntilUtc) }), tone: 'warn' };
  }
  if (user.consoleSignIn === false) {
    return { text: kit.t('users.state.apiOnly'), tone: 'none' };
  }
  if (user.passwordChangeRequired === true) {
    return { text: kit.t('users.state.mustChange'), tone: 'none' };
  }
  if ((user.activeSessions ?? 0) > 0) {
    return { text: kit.t('users.state.signedIn'), tone: 'none' };
  }
  if (user.lastSignInUtc == null) {
    return { text: kit.t('users.state.neverSignedIn', { date: formatUtcDay(user.createdUtc) }), tone: 'none' };
  }
  return { text: kit.t('users.state.signedOut'), tone: 'none' };
}

export function signInMethod(user: User, requireSecondFactor: boolean, kit: Kit, provider?: string): Sentence {
  if (user.consoleSignIn === false) {
    return { text: kit.t('users.method.apiOnly'), tone: 'none' };
  }
  if (user.signIn === 'sso') {
    return { text: provider === undefined || provider === '' ? kit.t('users.method.ssoUnnamed') : kit.t('users.method.sso', { provider }), tone: 'none' };
  }
  if (user.secondFactorEnabled) {
    return { text: kit.t('users.method.authenticator'), tone: 'none' };
  }
  if (requireSecondFactor) {
    return { text: kit.t('users.method.notSetUp'), tone: 'warn' };
  }
  return { text: kit.t('users.method.password'), tone: 'none' };
}

export function enabledAdministrators(users: readonly User[]): number {
  return users.filter((user) => user.enabled && user.role === 'administrator').length;
}

export function isLastAdministrator(user: User, users: readonly User[]): boolean {
  return user.enabled && user.role === 'administrator' && enabledAdministrators(users) <= 1;
}

function csvCell(value: string): string {
  return /[",\r\n]/.test(value) || /^[=+\-@]/.test(value) ? `"${value.replaceAll('"', '""').replace(/^([=+\-@])/, "'$1")}"` : value;
}

export function usersCsv(users: readonly User[], requireSecondFactor: boolean, now: Date, kit: Kit, provider?: string): string {
  const header = ['userName', 'name', 'role', 'state', 'signsInWith', 'lastSignIn', 'from'].map((column) => kit.t(`users.csv.${column}`));
  const rows = users.map((user) => [
    user.userName,
    user.displayName,
    kit.t(`role.${user.role}`),
    userState(user, now, kit).text,
    signInMethod(user, requireSecondFactor, kit, provider).text,
    user.lastSignInUtc == null ? '' : new Date(user.lastSignInUtc).toISOString(),
    user.lastSignInAddress ?? ''
  ]);
  return [header, ...rows].map((row) => row.map(csvCell).join(',')).join('\r\n') + '\r\n';
}

export interface LockoutPreset {
  threshold: number;
  baseSeconds: number;
  maxSeconds: number;
}

export const lockoutPresets: readonly LockoutPreset[] = [
  { threshold: 5, baseSeconds: 60, maxSeconds: 900 },
  { threshold: 10, baseSeconds: 60, maxSeconds: 900 },
  { threshold: 3, baseSeconds: 300, maxSeconds: 3600 }
];

export function lockoutKey(preset: LockoutPreset): string {
  return `${preset.threshold}/${preset.baseSeconds}/${preset.maxSeconds}`;
}

export function lockoutChoices(current: LockoutPreset): LockoutPreset[] {
  return lockoutPresets.some((preset) => lockoutKey(preset) === lockoutKey(current)) ? [...lockoutPresets] : [...lockoutPresets, current];
}

export function durationText(seconds: number, kit: Kit): string {
  if (seconds % 86400 === 0) {
    return kit.plural('users.duration.days', seconds / 86400);
  }
  if (seconds % 3600 === 0) {
    return kit.plural('users.duration.hours', seconds / 3600);
  }
  if (seconds % 60 === 0) {
    return kit.plural('users.duration.minutes', seconds / 60);
  }
  return kit.plural('users.duration.seconds', seconds);
}

export function lockoutText(preset: LockoutPreset, kit: Kit): string {
  return kit.plural('users.rules.lockoutChoice', preset.threshold, { base: durationText(preset.baseSeconds, kit), max: durationText(preset.maxSeconds, kit) });
}

export const idleChoices: readonly number[] = [15, 30, 60, 120];
export const absoluteChoices: readonly number[] = [480, 720, 1440];
export const passwordChoices: readonly number[] = [12, 14, 16, 20];
export const tokenLifeChoices: readonly (number | null)[] = [30, 90, 365, null];

export function withCurrentValue<T extends number | null>(choices: readonly T[], current: T): T[] {
  return choices.includes(current) ? [...choices] : [...choices, current].sort((a, b) => (a ?? Number.MAX_SAFE_INTEGER) - (b ?? Number.MAX_SAFE_INTEGER));
}

export function tokenLifeText(days: number | null, kit: Kit): string {
  if (days === null) {
    return kit.t('users.rules.noLimit');
  }
  return days % 365 === 0 ? kit.plural('users.duration.years', days / 365) : kit.plural('users.duration.days', days);
}

export function rulesFrom(settings: SecuritySettings): Required<Omit<SecuritySettings, 'apiTokenMaxLifetimeDays'>> & { apiTokenMaxLifetimeDays: number | null } {
  return {
    sessionIdleTimeoutMinutes: settings.sessionIdleTimeoutMinutes ?? 30,
    sessionAbsoluteTimeoutMinutes: settings.sessionAbsoluteTimeoutMinutes ?? 720,
    lockoutThreshold: settings.lockoutThreshold ?? 5,
    lockoutBaseSeconds: settings.lockoutBaseSeconds ?? 60,
    lockoutMaxSeconds: settings.lockoutMaxSeconds ?? 900,
    requireSecondFactor: settings.requireSecondFactor ?? false,
    minimumPasswordLength: settings.minimumPasswordLength ?? 12,
    apiTokenMaxLifetimeDays: settings.apiTokenMaxLifetimeDays ?? null
  };
}

export function impactSentences(impact: SignInRulesImpact, kit: Kit): Sentence[] {
  const sentences: Sentence[] = [];
  if (impact.sessionsEnding > 0) {
    sentences.push({ text: kit.plural('users.impact.sessionsEnding', impact.sessionsEnding), tone: 'warn' });
  }
  if (impact.usersWithoutSecondFactor > 0) {
    sentences.push({ text: kit.plural('users.impact.enrol', impact.usersWithoutSecondFactor), tone: 'warn' });
  }
  if (impact.tokensStopping > 0) {
    sentences.push({ text: kit.plural('users.impact.tokensStopping', impact.tokensStopping), tone: 'warn' });
  }
  if (impact.tokensShortened > 0) {
    sentences.push({ text: kit.plural('users.impact.tokensShortened', impact.tokensShortened), tone: 'none' });
  }
  if (impact.passwordMinimumRaised) {
    sentences.push({ text: kit.t('users.impact.password'), tone: 'none' });
  }
  if (impact.lockoutChanged) {
    sentences.push({ text: kit.t('users.impact.lockout'), tone: 'none' });
  }
  if (impact.changes.length > 0 && sentences.length === 0) {
    sentences.push({ text: kit.t('users.impact.nothingElse'), tone: 'none' });
  }
  return sentences;
}

export function tokenEnd(token: ApiToken): string | null {
  const ends = [token.expiresUtc, token.lifetimeEndUtc].filter((value): value is string => value != null).map((value) => new Date(value).getTime());
  return ends.length === 0 ? null : new Date(Math.min(...ends)).toISOString();
}

export function tokenExpiry(token: ApiToken, now: Date, kit: Kit): Sentence {
  const end = tokenEnd(token);
  if (end !== null && new Date(end).getTime() <= now.getTime()) {
    return { text: kit.t('users.tokens.expired', { date: formatUtcDay(end) }), tone: 'none' };
  }
  if (end === null) {
    const age = Math.floor((now.getTime() - new Date(token.createdUtc).getTime()) / 86400000);
    const unused = token.lastUsedUtc == null ? null : Math.floor((now.getTime() - new Date(token.lastUsedUtc).getTime()) / 86400000);
    const parts = [kit.t('users.tokens.never'), kit.plural('users.tokens.age', age)];
    if (unused !== null && unused >= 30) {
      parts.push(kit.plural('users.tokens.unused', unused));
    }
    return { text: parts.join(', '), tone: 'warn' };
  }
  if (token.expiresUtc == null || (token.lifetimeEndUtc != null && token.lifetimeEndUtc < token.expiresUtc)) {
    return { text: kit.t('users.tokens.byRule', { date: formatUtcDay(end) }), tone: 'none' };
  }
  return { text: formatUtcDay(end), tone: 'none' };
}

export function isActiveToken(token: ApiToken, now: Date): boolean {
  const end = tokenEnd(token);
  return token.revokedUtc == null && (end === null || new Date(end).getTime() > now.getTime());
}

export function browserText(session: Session, kit: Kit): string {
  const base =
    session.browser != null && session.platform != null
      ? kit.t('users.sessions.browserOn', { browser: session.browser, platform: session.platform })
      : (session.browser ?? session.platform ?? kit.t('users.sessions.unknownBrowser'));
  return session.current ? kit.t('users.sessions.thisSession', { browser: base }) : base;
}

export function expiryChoices(maxDays: number | null): string[] {
  const base = ['30', '90', '365'];
  if (maxDays === null) {
    return [...base, 'never'];
  }
  const allowed = base.filter((choice) => Number(choice) <= maxDays);
  if (!allowed.includes(String(maxDays))) {
    allowed.push(String(maxDays));
  }
  return allowed;
}

export function expiresUtc(choice: string, now: Date): string | null {
  return choice === 'never' ? null : new Date(now.getTime() + Number(choice) * 86400000 - 60000).toISOString();
}
