import { hostTabs, type HostTab } from './overview';

export type SourceTab = 'summary' | 'databases' | 'jobs' | 'backups' | 'drills' | 'checks';

export const sourceTabs: readonly SourceTab[] = ['summary', 'databases', 'jobs', 'backups', 'drills', 'checks'];

export type UsersTab = 'users' | 'tokens' | 'sessions' | 'rules' | 'sso';

export const usersTabs: readonly UsersTab[] = ['users', 'tokens', 'sessions', 'rules', 'sso'];

export type LeaveGuard = (href: string) => boolean;

export type Route =
  | { name: 'host'; tab?: HostTab }
  | { name: 'source'; id: string; tab?: SourceTab; runId?: number }
  | { name: 'restore'; id: string; database: string | null; backup: string | null }
  | { name: 'add-source' }
  | { name: 'edit-source'; id: string }
  | { name: 'edit-target'; id: string }
  | { name: 'add-target' }
  | { name: 'targets' }
  | { name: 'target'; id: string }
  | { name: 'keys' }
  | { name: 'key'; id: string }
  | { name: 'users'; tab: UsersTab }
  | { name: 'system' }
  | { name: 'notifications' }
  | { name: 'secret-sources' }
  | { name: 'audit' }
  | { name: 'security' }
  | { name: 'authenticator' }
  | { name: 'sign-in'; returnTo: string | null }
  | { name: 'setup' }
  | { name: 'not-found'; path: string };

export const paths = {
  host: '/',
  overview: '/overview/',
  signIn: '/sign-in',
  setup: '/setup',
  system: '/administration/system',
  audit: '/administration/audit',
  notifications: '/administration/notifications',
  secretSources: '/administration/secret-sources',
  security: '/account/security',
  authenticator: '/account/security/authenticator',
  addSource: '/add-source',
  addTarget: '/add-target',
  targetList: '/storage-targets',
  sources: '/sources/',
  targets: '/storage-targets/',
  keys: '/keys/',
  keyList: '/keys',
  users: '/administration/users'
} as const;

const publicPaths: readonly string[] = [paths.signIn, paths.setup];

function decode(segment: string): string | null {
  try {
    const value = decodeURIComponent(segment);
    return value === '' ? null : value;
  } catch {
    return null;
  }
}

export function safeReturnTo(value: string | null | undefined): string | null {
  if (value === null || value === undefined || !value.startsWith('/')) {
    return null;
  }
  const second = value.charAt(1);
  if (second === '/' || second === '\\') {
    return null;
  }
  const path = value.split(/[?#]/)[0] ?? '';
  return publicPaths.includes(path) ? null : value;
}

export function matchRoute(pathname: string, search = ''): Route {
  const path = pathname.length > 1 && pathname.endsWith('/') ? pathname.slice(0, -1) : pathname;
  if (path === '' || path === paths.host) {
    return { name: 'host' };
  }
  if (path.startsWith(paths.overview)) {
    const tab = path.slice(paths.overview.length) as HostTab;
    return hostTabs.includes(tab) && tab !== 'summary' ? { name: 'host', tab } : { name: 'not-found', path: pathname };
  }
  if (path === paths.signIn) {
    return { name: 'sign-in', returnTo: safeReturnTo(new URLSearchParams(search).get('returnTo')) };
  }
  if (path === paths.setup) {
    return { name: 'setup' };
  }
  if (path === paths.system) {
    return { name: 'system' };
  }
  if (path === paths.audit) {
    return { name: 'audit' };
  }
  if (path === paths.notifications) {
    return { name: 'notifications' };
  }
  if (path === paths.secretSources) {
    return { name: 'secret-sources' };
  }
  if (path === paths.security) {
    return { name: 'security' };
  }
  if (path === paths.authenticator) {
    return { name: 'authenticator' };
  }
  if (path === paths.addSource) {
    return { name: 'add-source' };
  }
  if (path === paths.addTarget) {
    return { name: 'add-target' };
  }
  if (path === paths.targetList) {
    return { name: 'targets' };
  }
  if (path === paths.keyList) {
    return { name: 'keys' };
  }
  if (path === paths.users) {
    return { name: 'users', tab: 'users' };
  }
  if (path.startsWith(`${paths.users}/`)) {
    const tab = path.slice(paths.users.length + 1) as UsersTab;
    if (tab !== 'users' && usersTabs.includes(tab)) {
      return { name: 'users', tab };
    }
  }
  if (path.startsWith(paths.sources)) {
    const parts = path.slice(paths.sources.length).split('/');
    const id = decode(parts[0] ?? '');
    if (id !== null && parts.length === 2 && parts[1] === 'edit') {
      return { name: 'edit-source', id };
    }
    if (id !== null && parts.length === 2 && parts[1] === 'restore') {
      const query = new URLSearchParams(search);
      return { name: 'restore', id, database: query.get('database') || null, backup: query.get('backup') || null };
    }
    const tab = parts[1] as SourceTab | undefined;
    if (id !== null && tab !== undefined && tab !== 'summary' && sourceTabs.includes(tab)) {
      if (parts.length === 2) {
        return { name: 'source', id, tab };
      }
      const runId = Number(parts[3]);
      if ((tab === 'backups' || tab === 'drills') && parts.length === 4 && parts[2] === 'runs' && /^[0-9]+$/.test(parts[3] ?? '') && Number.isSafeInteger(runId)) {
        return { name: 'source', id, tab, runId };
      }
    }
  }
  if (path.startsWith(paths.targets)) {
    const parts = path.slice(paths.targets.length).split('/');
    const id = decode(parts[0] ?? '');
    if (id !== null && parts.length === 2 && parts[1] === 'edit') {
      return { name: 'edit-target', id };
    }
  }
  const prefixes = [
    [paths.sources, 'source'],
    [paths.targets, 'target'],
    [paths.keys, 'key']
  ] as const;
  for (const [prefix, name] of prefixes) {
    if (path.startsWith(prefix)) {
      const rest = path.slice(prefix.length);
      const id = rest.includes('/') ? null : decode(rest);
      if (id !== null) {
        return { name, id };
      }
    }
  }
  return { name: 'not-found', path: pathname };
}

export function hrefFor(route: Route): string {
  switch (route.name) {
    case 'host':
      return route.tab === undefined || route.tab === 'summary' ? paths.host : paths.overview + route.tab;
    case 'source': {
      const base = paths.sources + encodeURIComponent(route.id);
      if (route.tab === undefined || route.tab === 'summary') {
        return base;
      }
      return route.runId === undefined ? `${base}/${route.tab}` : `${base}/${route.tab}/runs/${route.runId}`;
    }
    case 'restore': {
      const query = new URLSearchParams();
      if (route.database !== null) {
        query.set('database', route.database);
      }
      if (route.backup !== null) {
        query.set('backup', route.backup);
      }
      const text = query.toString();
      return `${paths.sources}${encodeURIComponent(route.id)}/restore${text === '' ? '' : `?${text}`}`;
    }
    case 'target':
      return paths.targets + encodeURIComponent(route.id);
    case 'edit-source':
      return `${paths.sources}${encodeURIComponent(route.id)}/edit`;
    case 'edit-target':
      return `${paths.targets}${encodeURIComponent(route.id)}/edit`;
    case 'keys':
      return paths.keyList;
    case 'key':
      return paths.keys + encodeURIComponent(route.id);
    case 'users':
      return route.tab === 'users' ? paths.users : `${paths.users}/${route.tab}`;
    case 'system':
      return paths.system;
    case 'audit':
      return paths.audit;
    case 'notifications':
      return paths.notifications;
    case 'secret-sources':
      return paths.secretSources;
    case 'security':
      return paths.security;
    case 'authenticator':
      return paths.authenticator;
    case 'add-source':
      return paths.addSource;
    case 'add-target':
      return paths.addTarget;
    case 'targets':
      return paths.targetList;
    case 'setup':
      return paths.setup;
    case 'sign-in':
      return route.returnTo === null ? paths.signIn : `${paths.signIn}?returnTo=${encodeURIComponent(route.returnTo)}`;
    case 'not-found':
      return route.path;
  }
}

export function signInHref(returnTo: string | null): string {
  return hrefFor({ name: 'sign-in', returnTo: safeReturnTo(returnTo) });
}

export function isPublic(route: Route): boolean {
  return route.name === 'sign-in' || route.name === 'setup';
}

export function shouldIntercept(event: MouseEvent, anchor: HTMLAnchorElement, origin: string): boolean {
  if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
    return false;
  }
  const href = anchor.getAttribute('href');
  if ((anchor.target !== '' && anchor.target !== '_self') || anchor.hasAttribute('download') || href === null || href.startsWith('#')) {
    return false;
  }
  if (anchor.origin !== origin) {
    return false;
  }
  return !(anchor.pathname === '/api' || anchor.pathname.startsWith('/api/') || anchor.pathname === '/healthz');
}

class Router {
  location = $state(typeof window === 'undefined' ? '/' : window.location.pathname + window.location.search);
  route = $derived(matchRoute(this.location.split('?')[0] ?? '/', this.location.includes('?') ? this.location.slice(this.location.indexOf('?')) : ''));
  #guard: LeaveGuard | null = null;

  guard(check: LeaveGuard): () => void {
    this.#guard = check;
    return () => {
      if (this.#guard === check) {
        this.#guard = null;
      }
    };
  }

  #allowed(href: string): boolean {
    return href === this.location || this.#guard === null || this.#guard(href);
  }

  navigate(href: string, options: { replace?: boolean } = {}): void {
    if (href === this.location) {
      return;
    }
    if (options.replace) {
      window.history.replaceState(null, '', href);
    } else {
      window.history.pushState(null, '', href);
    }
    this.location = window.location.pathname + window.location.search;
  }

  current(): string {
    return this.location;
  }

  start(): () => void {
    const onPopState = (): void => {
      const target = window.location.pathname + window.location.search;
      if (!this.#allowed(target)) {
        window.history.pushState(null, '', this.location);
        return;
      }
      this.location = target;
    };
    const onClick = (event: MouseEvent): void => {
      const anchor = event.target instanceof Element ? event.target.closest('a') : null;
      if (anchor instanceof HTMLAnchorElement && shouldIntercept(event, anchor, window.location.origin)) {
        event.preventDefault();
        const target = anchor.pathname + anchor.search;
        if (this.#allowed(target)) {
          this.navigate(target);
        }
      }
    };
    const onBeforeUnload = (event: BeforeUnloadEvent): void => {
      if (this.#guard !== null && !this.#guard('')) {
        event.preventDefault();
      }
    };
    window.addEventListener('popstate', onPopState);
    window.addEventListener('beforeunload', onBeforeUnload);
    document.addEventListener('click', onClick);
    return () => {
      window.removeEventListener('popstate', onPopState);
      window.removeEventListener('beforeunload', onBeforeUnload);
      document.removeEventListener('click', onClick);
    };
  }
}

export const router = new Router();
