import { describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  NetworkError,
  buildPath,
  createClient,
  fileNameFromDisposition,
  formatIfMatch,
  nextPage,
  pageQuery,
  parseRetryAfter,
  versionFromETag,
  type ClientHooks
} from './client';

interface Recorded {
  url: string;
  init: RequestInit;
  headers: Headers;
}

function json(status: number, body: unknown, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

function problem(status: number, code: string, title: string, extra: Record<string, unknown> = {}, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify({ type: `urn:laganor:problem:${code}`, title, status, code, traceId: 'trace-1', ...extra }), {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers }
  });
}

function setup(respond: (request: Recorded) => Response | Promise<Response>, overrides: Partial<ClientHooks> = {}) {
  const requests: Recorded[] = [];
  const hooks = {
    csrfToken: vi.fn(() => 'csrf-value'),
    language: vi.fn(() => 'tr'),
    onUnauthorized: vi.fn(),
    onSetupRequired: vi.fn(),
    onConnectionChange: vi.fn(),
    ...overrides
  };
  const fetcher = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = { url: String(input), init: init ?? {}, headers: new Headers(init?.headers) };
    requests.push(request);
    return respond(request);
  });
  return { client: createClient(hooks, fetcher as unknown as typeof fetch), hooks, requests };
}

describe('api client', () => {
  it('sends the CSRF token only on unsafe requests', async () => {
    const { client, requests } = setup(() => json(200, {}));

    await client.get('/sources');
    await client.post('/sources', { name: 'x' });
    await client.put('/sources/a', {}, { ifMatch: 3 });
    await client.patch('/users/a', {});
    await client.delete('/sources/a', { ifMatch: '"4"' });

    expect(requests.map((request) => [request.init.method, request.headers.get('X-CSRF-Token')])).toEqual([
      ['GET', null],
      ['POST', 'csrf-value'],
      ['PUT', 'csrf-value'],
      ['PATCH', 'csrf-value'],
      ['DELETE', 'csrf-value']
    ]);
    expect(requests[2]?.headers.get('If-Match')).toBe('"3"');
    expect(requests[4]?.headers.get('If-Match')).toBe('"4"');
  });

  it('omits the CSRF header when there is no session token', async () => {
    const { client, requests } = setup(() => json(200, {}), { csrfToken: () => null });
    await client.post('/auth/sign-in', { userName: 'a', password: 'b' });
    expect(requests[0]?.headers.has('X-CSRF-Token')).toBe(false);
  });

  it('sends the UI language, JSON headers and same-origin credentials', async () => {
    const { client, requests } = setup(() => json(200, { ok: true }));
    const response = await client.post<{ ok: boolean }>('/sources', { name: 'x' });

    const request = requests[0];
    expect(request?.url).toBe('/api/v1/sources');
    expect(request?.headers.get('Accept-Language')).toBe('tr');
    expect(request?.headers.get('Accept')).toBe('application/json');
    expect(request?.headers.get('Content-Type')).toBe('application/json');
    expect(request?.init.credentials).toBe('same-origin');
    expect(request?.init.body).toBe('{"name":"x"}');
    expect(response.data).toEqual({ ok: true });
  });

  it('returns the ETag of single resources and handles empty bodies', async () => {
    const { client } = setup((request) => (request.init.method === 'DELETE' ? new Response(null, { status: 204 }) : json(200, { id: 'a' }, { ETag: '"7"' })));
    const read = await client.get('/sources/a');
    expect(read.etag).toBe('"7"');
    expect(versionFromETag(read.etag)).toBe(7);
    const removed = await client.delete('/sources/a', { ifMatch: 7 });
    expect(removed.status).toBe(204);
    expect(removed.data).toBeUndefined();
  });

  it('parses problem details into a typed error', async () => {
    const { client, hooks } = setup(() =>
      problem(400, 'api.validation-failed', 'Do\u011frulama ba\u015far\u0131s\u0131z.', {
        errors: [{ field: 'connection.port', code: 'validation.out-of-range', message: 'Port aral\u0131k d\u0131\u015f\u0131nda.' }]
      })
    );

    const error = await client.post('/sources', {}).catch((caught: unknown) => caught);

    expect(error).toBeInstanceOf(ApiError);
    const apiError = error as ApiError;
    expect(apiError.status).toBe(400);
    expect(apiError.code).toBe('api.validation-failed');
    expect(apiError.title).toBe('Do\u011frulama ba\u015far\u0131s\u0131z.');
    expect(apiError.traceId).toBe('trace-1');
    expect(apiError.fieldError('connection.port')?.code).toBe('validation.out-of-range');
    expect(hooks.onUnauthorized).not.toHaveBeenCalled();
    expect(hooks.onConnectionChange).toHaveBeenLastCalledWith(true);
  });

  it('reads Retry-After from rate-limited answers', async () => {
    const { client } = setup(() => problem(429, 'api.rate-limited', 'Too many requests.', {}, { 'Retry-After': '42' }));
    const error = (await client.post('/auth/sign-in', {}, { allowUnauthorized: true }).catch((caught: unknown) => caught)) as ApiError;
    expect(error.status).toBe(429);
    expect(error.retryAfterSeconds).toBe(42);
  });

  it('reports 401 answers unless the caller handles them', async () => {
    const { client, hooks } = setup(() => problem(401, 'auth.unauthenticated', 'Sign in.'));

    await expect(client.get('/auth/me')).rejects.toBeInstanceOf(ApiError);
    expect(hooks.onUnauthorized).toHaveBeenCalledTimes(1);

    await expect(client.post('/auth/sign-in', {}, { allowUnauthorized: true })).rejects.toMatchObject({ status: 401 });
    expect(hooks.onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it('reports the setup state', async () => {
    const { client, hooks } = setup(() => problem(503, 'server.setup-required', 'Setup is required.'));
    await expect(client.get('/sources')).rejects.toMatchObject({ code: 'server.setup-required' });
    expect(hooks.onSetupRequired).toHaveBeenCalledTimes(1);
    expect(hooks.onConnectionChange).toHaveBeenLastCalledWith(true);
  });

  it('treats a gateway error without problem details as a lost connection', async () => {
    const { client, hooks } = setup(() => new Response('Bad gateway', { status: 502, headers: { 'Content-Type': 'text/plain' } }));
    const error = (await client.get('/sources').catch((caught: unknown) => caught)) as ApiError;
    expect(error.code).toBe('');
    expect(error.status).toBe(502);
    expect(hooks.onConnectionChange).toHaveBeenLastCalledWith(false);
  });

  it('turns network failures into a NetworkError and reports the connection', async () => {
    const { client, hooks } = setup(() => {
      throw new TypeError('Failed to fetch');
    });
    await expect(client.get('/sources')).rejects.toBeInstanceOf(NetworkError);
    expect(hooks.onConnectionChange).toHaveBeenLastCalledWith(false);
  });

  it('passes aborts through without touching the connection state', async () => {
    const { client, hooks } = setup(() => {
      throw new DOMException('The operation was aborted.', 'AbortError');
    });
    await expect(client.get('/sources')).rejects.toMatchObject({ name: 'AbortError' });
    expect(hooks.onConnectionChange).not.toHaveBeenCalled();
  });

  it('requests pages with offset, limit and filters', async () => {
    const { client, requests } = setup(() => json(200, { items: [], offset: 0, limit: 1, total: 3 }));
    const page = await client.page('/operations', { limit: 1 }, { state: 'failed', kind: undefined });
    expect(requests[0]?.url).toBe('/api/v1/operations?state=failed&offset=0&limit=1');
    expect(page.data.total).toBe(3);
  });
});

describe('api helpers', () => {
  it('formats and reads entity tags', () => {
    expect(formatIfMatch(0)).toBe('"0"');
    expect(formatIfMatch(12)).toBe('"12"');
    expect(formatIfMatch('"12"')).toBe('"12"');
    expect(formatIfMatch('12')).toBe('"12"');
    expect(() => formatIfMatch(-1)).toThrow(RangeError);
    expect(() => formatIfMatch(1.5)).toThrow(RangeError);
    expect(() => formatIfMatch('W/"1"')).toThrow(RangeError);
    expect(versionFromETag('"5"')).toBe(5);
    expect(versionFromETag('W/"5"')).toBeNull();
    expect(versionFromETag(null)).toBeNull();
    expect(versionFromETag('"abc"')).toBeNull();
  });

  it('validates paging and finds the next page', () => {
    expect(pageQuery()).toEqual({ offset: 0, limit: 50 });
    expect(pageQuery({ offset: 100, limit: 500 })).toEqual({ offset: 100, limit: 500 });
    expect(() => pageQuery({ limit: 0 })).toThrow(RangeError);
    expect(() => pageQuery({ limit: 501 })).toThrow(RangeError);
    expect(() => pageQuery({ offset: -1 })).toThrow(RangeError);
    expect(nextPage({ items: [1, 2], offset: 0, limit: 2, total: 5 })).toEqual({ offset: 2, limit: 2 });
    expect(nextPage({ items: [5], offset: 4, limit: 2, total: 5 })).toBeNull();
    expect(nextPage({ items: [], offset: 0, limit: 2, total: 0 })).toBeNull();
  });

  it('builds query strings without empty values', () => {
    expect(buildPath('/audit', { action: 'source.', actor: '', limit: 10, from: null })).toBe('/api/v1/audit?action=source.&limit=10');
    expect(buildPath('/audit')).toBe('/api/v1/audit');
  });

  it('parses Retry-After seconds and dates', () => {
    expect(parseRetryAfter('30')).toBe(30);
    expect(parseRetryAfter(null)).toBeNull();
    expect(parseRetryAfter('soon')).toBeNull();
    const now = Date.parse('2026-12-01T10:00:00Z');
    expect(parseRetryAfter('Tue, 01 Dec 2026 10:00:20 GMT', now)).toBe(20);
  });
});

describe('fileNameFromDisposition', () => {
  it('reads the encoded name first, then the plain one, and never keeps a folder', () => {
    expect(fileNameFromDisposition("attachment; filename=laganor-support-20261204-031500.zip; filename*=UTF-8''laganor-support-20261204-031500.zip")).toBe('laganor-support-20261204-031500.zip');
    expect(fileNameFromDisposition("attachment; filename*=UTF-8''r%C3%A9sum%C3%A9.json")).toBe('r\u00e9sum\u00e9.json');
    expect(fileNameFromDisposition('attachment; filename="laganor-configuration.json"')).toBe('laganor-configuration.json');
    expect(fileNameFromDisposition('attachment; filename="..\\..\\evil.zip"')).toBe('evil.zip');
    expect(fileNameFromDisposition('attachment; filename="a/b/c.zip"')).toBe('c.zip');
    expect(fileNameFromDisposition("attachment; filename*=UTF-8''%E0%A4%A")).toBeNull();
    expect(fileNameFromDisposition('attachment')).toBeNull();
    expect(fileNameFromDisposition(null)).toBeNull();
  });
});

describe('blob responses', () => {
  it('returns the body as a blob with the file name of the response', async () => {
    const hooks: ClientHooks = { csrfToken: () => 'csrf', language: () => 'en', onUnauthorized: () => {}, onSetupRequired: () => {}, onConnectionChange: () => {} };
    const fetcher = vi.fn(async () => new Response(new Uint8Array([80, 75, 3, 4]), { status: 200, headers: { 'Content-Type': 'application/zip', 'Content-Disposition': 'attachment; filename=bundle.zip' } }));
    const client = createClient(hooks, fetcher);

    const response = await client.post<Blob>('/system/support-bundle', undefined, { blob: true });

    expect(response.fileName).toBe('bundle.zip');
    expect(response.data.size).toBe(4);
    expect(new Headers((fetcher.mock.calls[0] as unknown as [string, RequestInit])[1].headers).get('X-CSRF-Token')).toBe('csrf');
  });
});
