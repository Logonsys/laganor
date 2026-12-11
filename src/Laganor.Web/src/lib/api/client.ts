import type { FieldError, Page } from './types';

export const apiBase = '/api/v1';
export const csrfHeader = 'X-CSRF-Token';
export const setupRequiredCode = 'server.setup-required';

const unsafeMethods = new Set(['POST', 'PUT', 'PATCH', 'DELETE']);

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly title: string;
  readonly fieldErrors: FieldError[];
  readonly retryAfterSeconds: number | null;
  readonly traceId: string | null;

  constructor(status: number, code: string, title: string, fieldErrors: FieldError[] = [], retryAfterSeconds: number | null = null, traceId: string | null = null) {
    super(code === '' ? `HTTP ${status}` : `${code} (HTTP ${status})`);
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
    this.title = title;
    this.fieldErrors = fieldErrors;
    this.retryAfterSeconds = retryAfterSeconds;
    this.traceId = traceId;
  }

  fieldError(field: string): FieldError | undefined {
    return this.fieldErrors.find((error) => error.field === field);
  }
}

export class NetworkError extends Error {
  constructor(cause: unknown) {
    super('The server could not be reached.', { cause });
    this.name = 'NetworkError';
  }
}

export interface ClientHooks {
  csrfToken(): string | null;
  language(): string;
  onUnauthorized(): void;
  onSetupRequired(): void;
  onConnectionChange(connected: boolean): void;
}

export type QueryValue = string | number | boolean | null | undefined;

export interface RequestOptions {
  body?: unknown;
  ifMatch?: string | number | null;
  query?: Record<string, QueryValue>;
  signal?: AbortSignal;
  allowUnauthorized?: boolean;
  text?: boolean;
  blob?: boolean;
}

export interface ApiResponse<T> {
  data: T;
  status: number;
  etag: string | null;
  fileName: string | null;
}

export interface PageRequest {
  offset?: number;
  limit?: number;
}

export const defaultPageLimit = 50;
export const maxPageLimit = 500;

export function formatIfMatch(value: string | number): string {
  if (typeof value === 'number') {
    if (!Number.isInteger(value) || value < 0) {
      throw new RangeError('A version is a non-negative integer.');
    }
    return `"${value}"`;
  }
  const trimmed = value.trim();
  if (trimmed.startsWith('W/')) {
    throw new RangeError('If-Match needs a strong entity tag.');
  }
  return trimmed.startsWith('"') ? trimmed : `"${trimmed}"`;
}

export function versionFromETag(etag: string | null | undefined): number | null {
  if (etag == null) {
    return null;
  }
  const match = /^"(\d+)"$/.exec(etag.trim());
  return match?.[1] === undefined ? null : Number(match[1]);
}

export function pageQuery(request: PageRequest = {}): Record<string, number> {
  const offset = request.offset ?? 0;
  const limit = request.limit ?? defaultPageLimit;
  if (!Number.isInteger(offset) || offset < 0) {
    throw new RangeError('The offset is a non-negative integer.');
  }
  if (!Number.isInteger(limit) || limit < 1 || limit > maxPageLimit) {
    throw new RangeError(`The limit is an integer from 1 to ${maxPageLimit}.`);
  }
  return { offset, limit };
}

export function nextPage<T>(page: Page<T>): PageRequest | null {
  const next = page.offset + page.items.length;
  return page.items.length > 0 && next < page.total ? { offset: next, limit: page.limit } : null;
}

export function buildPath(path: string, query?: Record<string, QueryValue>): string {
  const url = apiBase + path;
  if (query === undefined) {
    return url;
  }
  const parameters = new URLSearchParams();
  for (const [name, value] of Object.entries(query)) {
    if (value !== null && value !== undefined && value !== '') {
      parameters.append(name, String(value));
    }
  }
  const text = parameters.toString();
  return text === '' ? url : `${url}?${text}`;
}

export function fileNameFromDisposition(header: string | null): string | null {
  if (header === null) {
    return null;
  }
  const encoded = /filename\*\s*=\s*(?:UTF-8|utf-8)''([^;]+)/.exec(header);
  if (encoded !== null) {
    try {
      return safeFileName(decodeURIComponent((encoded[1] ?? '').trim()));
    } catch {
      return null;
    }
  }
  const plain = /filename\s*=\s*(?:"([^"]*)"|([^;]+))/.exec(header);
  return plain === null ? null : safeFileName((plain[1] ?? plain[2] ?? '').trim());
}

function safeFileName(name: string): string | null {
  const base = name.replace(/^.*[\\/]/, '');
  return base === '' ? null : base;
}

export function parseRetryAfter(value: string | null, now: number = Date.now()): number | null {
  if (value === null || value.trim() === '') {
    return null;
  }
  const trimmed = value.trim();
  if (/^\d+$/.test(trimmed)) {
    return Number(trimmed);
  }
  const date = Date.parse(trimmed);
  return Number.isNaN(date) ? null : Math.max(0, Math.ceil((date - now) / 1000));
}

function isProblemLike(value: unknown): value is { code?: unknown; title?: unknown; errors?: unknown; traceId?: unknown } {
  return typeof value === 'object' && value !== null;
}

function readFieldErrors(value: unknown): FieldError[] {
  if (!Array.isArray(value)) {
    return [];
  }
  return value
    .filter((item): item is Record<string, unknown> => typeof item === 'object' && item !== null)
    .map((item) => ({
      field: typeof item.field === 'string' ? item.field : '',
      code: typeof item.code === 'string' ? item.code : '',
      message: typeof item.message === 'string' ? item.message : ''
    }));
}

export async function toApiError(response: Response): Promise<ApiError> {
  const retryAfter = parseRetryAfter(response.headers.get('Retry-After'));
  const contentType = response.headers.get('Content-Type') ?? '';
  if (contentType.includes('json')) {
    try {
      const body: unknown = await response.json();
      if (isProblemLike(body)) {
        return new ApiError(
          response.status,
          typeof body.code === 'string' ? body.code : '',
          typeof body.title === 'string' ? body.title : '',
          readFieldErrors(body.errors),
          retryAfter,
          typeof body.traceId === 'string' ? body.traceId : null
        );
      }
    } catch {
      return new ApiError(response.status, '', '', [], retryAfter);
    }
  }
  return new ApiError(response.status, '', '', [], retryAfter);
}

function isAbort(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError';
}

export type ApiClient = ReturnType<typeof createClient>;

export function createClient(hooks: ClientHooks, fetcher: typeof fetch = (input, init) => fetch(input, init)) {
  async function request<T>(method: string, path: string, options: RequestOptions = {}): Promise<ApiResponse<T>> {
    const upper = method.toUpperCase();
    const headers = new Headers({ Accept: 'application/json', 'Accept-Language': hooks.language() });
    if (options.body !== undefined) {
      headers.set('Content-Type', 'application/json');
    }
    if (unsafeMethods.has(upper)) {
      const token = hooks.csrfToken();
      if (token !== null && token !== '') {
        headers.set(csrfHeader, token);
      }
    }
    if (options.ifMatch !== undefined && options.ifMatch !== null) {
      headers.set('If-Match', formatIfMatch(options.ifMatch));
    }

    let response: Response;
    try {
      response = await fetcher(buildPath(path, options.query), {
        method: upper,
        headers,
        body: options.body === undefined ? null : JSON.stringify(options.body),
        credentials: 'same-origin',
        cache: 'no-store',
        signal: options.signal ?? null
      });
    } catch (error) {
      if (isAbort(error)) {
        throw error;
      }
      hooks.onConnectionChange(false);
      throw new NetworkError(error);
    }

    if (response.ok) {
      hooks.onConnectionChange(true);
      const fileName = fileNameFromDisposition(response.headers.get('Content-Disposition'));
      if (options.blob === true) {
        return { data: (await response.blob()) as T, status: response.status, etag: response.headers.get('ETag'), fileName };
      }
      const text = response.status === 204 ? '' : await response.text();
      return {
        data: (options.text === true ? text : text === '' ? undefined : JSON.parse(text)) as T,
        status: response.status,
        etag: response.headers.get('ETag'),
        fileName
      };
    }

    const error = await toApiError(response);
    hooks.onConnectionChange(error.code !== '' || response.status < 500);
    if (error.status === 401 && !options.allowUnauthorized) {
      hooks.onUnauthorized();
    } else if (error.status === 503 && error.code === setupRequiredCode) {
      hooks.onSetupRequired();
    }
    throw error;
  }

  return {
    request,
    get: <T>(path: string, options?: RequestOptions) => request<T>('GET', path, options),
    post: <T>(path: string, body?: unknown, options?: RequestOptions) => request<T>('POST', path, { ...options, body }),
    put: <T>(path: string, body: unknown, options?: RequestOptions) => request<T>('PUT', path, { ...options, body }),
    patch: <T>(path: string, body: unknown, options?: RequestOptions) => request<T>('PATCH', path, { ...options, body }),
    delete: <T>(path: string, options?: RequestOptions) => request<T>('DELETE', path, options),
    page: <T>(path: string, page: PageRequest = {}, filters: Record<string, QueryValue> = {}, options?: RequestOptions) =>
      request<Page<T>>('GET', path, { ...options, query: { ...filters, ...pageQuery(page) } })
  };
}
