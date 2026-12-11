import { describe, expect, it } from 'vitest';
import { hrefFor, isPublic, matchRoute, router, safeReturnTo, shouldIntercept, signInHref, type Route } from './router.svelte';

describe('routes', () => {
  it('match every page', () => {
    expect(matchRoute('/')).toEqual({ name: 'host' });
    expect(matchRoute('')).toEqual({ name: 'host' });
    expect(matchRoute('/sources/erp')).toEqual({ name: 'source', id: 'erp' });
    expect(matchRoute('/sources/erp/')).toEqual({ name: 'source', id: 'erp' });
    expect(matchRoute('/sources/erp/backups')).toEqual({ name: 'source', id: 'erp', tab: 'backups' });
    expect(matchRoute('/sources/erp/checks')).toEqual({ name: 'source', id: 'erp', tab: 'checks' });
    expect(matchRoute('/sources/erp/backups/runs/42')).toEqual({ name: 'source', id: 'erp', tab: 'backups', runId: 42 });
    expect(matchRoute('/sources/erp/drills')).toEqual({ name: 'source', id: 'erp', tab: 'drills' });
    expect(matchRoute('/sources/erp/drills/runs/3')).toEqual({ name: 'source', id: 'erp', tab: 'drills', runId: 3 });
    expect(matchRoute('/sources/erp/checks/runs/3')).toEqual({ name: 'not-found', path: '/sources/erp/checks/runs/3' });
    expect(matchRoute('/sources/erp/summary')).toEqual({ name: 'not-found', path: '/sources/erp/summary' });
    expect(matchRoute('/sources/erp/backups/runs/x')).toEqual({ name: 'not-found', path: '/sources/erp/backups/runs/x' });
    expect(matchRoute('/sources/erp/checks/runs/1')).toEqual({ name: 'not-found', path: '/sources/erp/checks/runs/1' });
    expect(hrefFor({ name: 'source', id: 'erp', tab: 'backups', runId: 7 })).toBe('/sources/erp/backups/runs/7');
    expect(hrefFor({ name: 'source', id: 'erp', tab: 'summary' })).toBe('/sources/erp');
    expect(matchRoute('/storage-targets/archive-s3')).toEqual({ name: 'target', id: 'archive-s3' });
    expect(matchRoute('/keys/3c16-b87b-02ed-2427')).toEqual({ name: 'key', id: '3c16-b87b-02ed-2427' });
    expect(matchRoute('/administration/system')).toEqual({ name: 'system' });
    expect(matchRoute('/administration/notifications')).toEqual({ name: 'notifications' });
    expect(matchRoute('/setup')).toEqual({ name: 'setup' });
    expect(matchRoute('/sign-in')).toEqual({ name: 'sign-in', returnTo: null });
    expect(matchRoute('/sign-in', '?returnTo=%2Fsources%2Ferp')).toEqual({ name: 'sign-in', returnTo: '/sources/erp' });
  });

  it('send unknown paths to the not-found page', () => {
    expect(matchRoute('/sources')).toEqual({ name: 'not-found', path: '/sources' });
    expect(matchRoute('/sources/a/b')).toEqual({ name: 'not-found', path: '/sources/a/b' });
    expect(matchRoute('/sources/%E0%A4%A')).toEqual({ name: 'not-found', path: '/sources/%E0%A4%A' });
    expect(matchRoute('/nothing-here')).toEqual({ name: 'not-found', path: '/nothing-here' });
  });

  it('build links that match back to the same route', () => {
    const routes: Route[] = [
      { name: 'host' },
      { name: 'source', id: 'a b/c' },
      { name: 'target', id: 'vault' },
      { name: 'key', id: 'k-1' },
      { name: 'system' },
      { name: 'notifications' },
      { name: 'setup' }
    ];
    for (const route of routes) {
      const href = hrefFor(route);
      const [path, search] = href.split('?');
      expect(matchRoute(path ?? '', search === undefined ? '' : `?${search}`)).toEqual(route);
    }
    expect(signInHref('/sources/erp')).toBe('/sign-in?returnTo=%2Fsources%2Ferp');
    expect(signInHref(null)).toBe('/sign-in');
  });

  it('accept only local return paths', () => {
    expect(safeReturnTo('/sources/erp?x=1')).toBe('/sources/erp?x=1');
    expect(safeReturnTo('/')).toBe('/');
    expect(safeReturnTo(['', '', 'evil.example'].join('/'))).toBeNull();
    expect(safeReturnTo('/\\evil.example')).toBeNull();
    expect(safeReturnTo('https:evil')).toBeNull();
    expect(safeReturnTo('/sign-in')).toBeNull();
    expect(safeReturnTo('/setup')).toBeNull();
    expect(safeReturnTo(null)).toBeNull();
    expect(matchRoute('/sign-in', `?returnTo=${encodeURIComponent(['', '', 'evil.example'].join('/'))}`)).toEqual({ name: 'sign-in', returnTo: null });
  });

  it('know the public pages', () => {
    expect(isPublic({ name: 'sign-in', returnTo: null })).toBe(true);
    expect(isPublic({ name: 'setup' })).toBe(true);
    expect(isPublic({ name: 'host' })).toBe(false);
  });
});

describe('link interception', () => {
  const origin = window.location.origin;

  function anchor(href: string, attributes: Record<string, string> = {}): HTMLAnchorElement {
    const element = document.createElement('a');
    element.setAttribute('href', href);
    for (const [name, value] of Object.entries(attributes)) {
      element.setAttribute(name, value);
    }
    return element;
  }

  const click = (init: MouseEventInit = {}): MouseEvent => new MouseEvent('click', { button: 0, cancelable: true, ...init });

  it('handles plain same-origin links', () => {
    expect(shouldIntercept(click(), anchor('/sources/erp'), origin)).toBe(true);
  });

  it('leaves everything else to the browser', () => {
    expect(shouldIntercept(click({ ctrlKey: true }), anchor('/sources/erp'), origin)).toBe(false);
    expect(shouldIntercept(click({ button: 1 }), anchor('/sources/erp'), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor('/sources/erp', { target: '_blank' }), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor('/sources/erp', { download: '' }), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor('#dock'), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor('/api/v1/openapi.json'), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor('/healthz'), origin)).toBe(false);
    expect(shouldIntercept(click(), anchor(['https:', '', 'other.example', 'x'].join('/')), origin)).toBe(false);
  });
});

describe('router', () => {
  it('follows the history API', () => {
    const stop = router.start();
    try {
      router.navigate('/sources/erp');
      expect(window.location.pathname).toBe('/sources/erp');
      expect(router.route).toEqual({ name: 'source', id: 'erp' });

      router.navigate('/administration/system', { replace: true });
      expect(router.route).toEqual({ name: 'system' });

      const link = document.createElement('a');
      link.href = '/storage-targets/vault';
      document.body.append(link);
      link.click();
      expect(router.route).toEqual({ name: 'target', id: 'vault' });
      link.remove();

      window.history.pushState(null, '', '/keys/k-1');
      window.dispatchEvent(new PopStateEvent('popstate'));
      expect(router.route).toEqual({ name: 'key', id: 'k-1' });
    } finally {
      stop();
      window.history.replaceState(null, '', '/');
    }
  });
});
