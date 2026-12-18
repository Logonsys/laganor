import { api } from './app.svelte';
import { ApiError } from './api/client';
import type {
  HostKey,
  Operation,
  PreflightCheck,
  ProtectionFacts,
  StorageAuthorizationStart,
  StorageKind,
  StorageTarget,
  TargetConnectionTest,
  TargetDraft,
  TargetDraftRequest
} from './api/types';
import { describeError, type ErrorText } from './errors';
import { waitForOperation } from './operations';
import type { FieldIssue } from './setup';
import { connectionFieldsKey, emptyTargetForm, snapshotTarget, targetChoiceIssues, targetFormFromDraft, toTargetRequest, withKind, type TargetForm } from './targetForm';

export type TargetAction = 'sync' | 'test' | 'host-key' | 'authorize' | 'protection' | 'checks' | 'acknowledge' | 'save' | 'discard';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export const hostKeySetting = 'hostKeyFingerprint';

export function fieldOf(apiField: string): string {
  if (apiField.startsWith('settings.')) {
    return apiField.slice('settings.'.length);
  }
  if (apiField.startsWith('secrets.')) {
    return apiField.slice('secrets.'.length);
  }
  return apiField === 'id' ? 'identifier' : apiField;
}

export class TargetDraftState {
  form = $state<TargetForm>(emptyTargetForm(null));
  draft = $state<TargetDraft | null>(null);
  test = $state<TargetConnectionTest | null>(null);
  hostKey = $state<HostKey | null>(null);
  protection = $state<ProtectionFacts | null>(null);
  busy = $state<TargetAction | null>(null);
  redirecting = $state(false);
  issues = $state<FieldIssue[]>([]);
  failure = $state<{ action: TargetAction; error: ErrorText } | null>(null);
  #synced: string | null = null;
  #syncedKey = $state<string | null>(null);
  #t: Translate;
  #kinds: () => readonly StorageKind[];

  constructor(kinds: () => readonly StorageKind[], t: Translate) {
    this.#kinds = kinds;
    this.#t = t;
  }

  get kind(): StorageKind | null {
    return this.#kinds().find((kind) => kind.kind === this.form.kind) ?? null;
  }

  get checks(): PreflightCheck[] {
    return this.draft?.checks?.result.checks ?? [];
  }

  get pendingWarnings(): PreflightCheck[] {
    return this.draft?.checks?.current ? this.checks.filter((check) => check.status === 'warning' || check.status === 'skipped') : [];
  }

  secretStored(name: string): boolean {
    return (this.draft?.secrets.some((secret) => secret.name === name && secret.set) ?? false) || (this.draft?.storedSecrets?.includes(name) ?? false);
  }

  get synced(): boolean {
    const request = this.request();
    const pending = request.secrets !== undefined && request.secrets !== null && Object.keys(request.secrets).length > 0;
    return this.draft !== null && !pending && connectionFieldsKey(this.form) === this.#syncedKey;
  }

  get editing(): string | null {
    return this.draft?.editsTargetId ?? null;
  }

  async open(targetId: string): Promise<boolean> {
    let opened = false;
    await this.run('sync', async () => {
      this.draft = (await api.post<TargetDraft>('/storage-target-drafts', { fromTargetId: targetId })).data;
      this.form = targetFormFromDraft(this.draft, this.#kinds().find((kind) => kind.kind === this.draft?.kind) ?? null);
      this.#synced = snapshotTarget({ ...this.request(), secrets: null });
      this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
      opened = true;
    });
    return opened;
  }

  async resume(draftId: string): Promise<boolean> {
    let opened = false;
    await this.run('sync', async () => {
      this.draft = (await api.get<TargetDraft>(`/storage-target-drafts/${encodeURIComponent(draftId)}`)).data;
      this.form = targetFormFromDraft(this.draft, this.#kinds().find((kind) => kind.kind === this.draft?.kind) ?? null);
      this.#synced = snapshotTarget({ ...this.request(), secrets: null });
      this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
      opened = true;
    });
    return opened;
  }

  async connectAccount(navigate: (url: string) => void): Promise<void> {
    if (this.redirecting) {
      return;
    }
    await this.run('authorize', async () => {
      if (!(await this.sync()) || this.draft === null) {
        return;
      }
      const started = (await api.post<StorageAuthorizationStart>(`${this.path()}/authorization`)).data;
      this.redirecting = true;
      navigate(started.authorizationUrl);
    });
  }

  start(kind: StorageKind | null): void {
    this.form = emptyTargetForm(kind);
  }

  chooseKind(kind: StorageKind): void {
    this.form = withKind(this.form, kind);
    this.resetConnectionResults();
  }

  resetConnectionResults(): void {
    this.test = null;
    this.hostKey = null;
    this.protection = null;
  }

  request(): TargetDraftRequest {
    return toTargetRequest(this.form, this.kind);
  }

  async sync(): Promise<boolean> {
    const local = targetChoiceIssues(this.form, this.kind, this.draft, this.#t);
    if (local.length > 0) {
      this.issues = local;
      return false;
    }
    const request = this.request();
    const key = snapshotTarget({ ...request, secrets: null });
    const hasSecrets = request.secrets !== undefined && request.secrets !== null;
    if (this.draft !== null && key === this.#synced && !hasSecrets) {
      return true;
    }
    this.issues = [];
    try {
      this.draft =
        this.draft === null
          ? (await api.post<TargetDraft>('/storage-target-drafts', request)).data
          : (await api.put<TargetDraft>(`/storage-target-drafts/${encodeURIComponent(this.draft.id)}`, request)).data;
      this.#synced = key;
      this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
      if (hasSecrets) {
        this.form = { ...this.form, secrets: {} };
      }
      return true;
    } catch (error) {
      if (error instanceof ApiError && error.status === 404 && this.draft !== null) {
        const edits = this.draft.editsTargetId ?? null;
        this.draft = edits === null ? null : (await api.post<TargetDraft>('/storage-target-drafts', { fromTargetId: edits })).data;
        this.#synced = null;
        this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
        return await this.sync();
      }
      this.issues = error instanceof ApiError ? error.fieldErrors.map((item) => ({ field: fieldOf(item.field), text: item.message })) : [];
      if (this.issues.length === 0) {
        this.fail('sync', error);
      }
      return false;
    }
  }

  async testConnection(): Promise<void> {
    await this.run('test', async () => {
      if (!(await this.sync())) {
        return;
      }
      if (this.kind?.description.verifiesHostKey && !this.hasPinnedKey()) {
        this.test = null;
        this.hostKey = (await api.post<HostKey>(`${this.path()}/host-key`)).data;
        return;
      }
      this.test = (await api.post<TargetConnectionTest>(`${this.path()}/test-connection`)).data;
      if (this.test.success) {
        await this.loadProtection();
      }
    });
  }

  async showHostKey(): Promise<void> {
    await this.run('host-key', async () => {
      if (!(await this.sync())) {
        return;
      }
      this.hostKey = (await api.post<HostKey>(`${this.path()}/host-key`)).data;
    });
  }

  async trustHostKey(): Promise<void> {
    if (this.hostKey === null) {
      return;
    }
    this.form = { ...this.form, values: { ...this.form.values, [hostKeySetting]: this.hostKey.fingerprint } };
    this.hostKey = null;
    await this.testConnection();
  }

  hasPinnedKey(): boolean {
    const value = this.form.values[hostKeySetting];
    return typeof value === 'string' && value.trim() !== '';
  }

  async loadProtection(): Promise<void> {
    if (this.draft === null || this.kind === null || this.kind.description.protection.kind === 'none') {
      this.protection = null;
      return;
    }
    this.protection = (await api.get<ProtectionFacts>(`${this.path()}/protection`)).data;
  }

  async runChecks(): Promise<void> {
    await this.run('checks', async () => {
      if (!(await this.sync())) {
        return;
      }
      const operation = (await api.post<Operation>(`${this.path()}/preflight`)).data;
      await waitForOperation(operation.id);
      this.draft = (await api.get<TargetDraft>(this.path())).data;
    });
  }

  async refreshTexts(): Promise<void> {
    if (this.draft === null || this.busy !== null) {
      return;
    }
    try {
      this.draft = (await api.get<TargetDraft>(this.path())).data;
    } catch {
      return;
    }
  }

  async acknowledge(acknowledged: boolean): Promise<void> {
    await this.run('acknowledge', async () => {
      this.draft = (await api.put<TargetDraft>(`${this.path()}/acknowledgement`, { acknowledged })).data;
    });
  }

  async save(enable: boolean): Promise<StorageTarget | null> {
    let saved: StorageTarget | null = null;
    await this.run('save', async () => {
      if (!(await this.sync())) {
        return;
      }
      try {
        saved = (await api.post<StorageTarget>(`${this.path()}/save`, this.editing === null ? { enable } : {})).data;
        this.draft = null;
        this.#synced = null;
        this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
      } catch (error) {
        if (error instanceof ApiError && error.fieldErrors.length > 0) {
          this.issues = error.fieldErrors.map((item) => ({ field: fieldOf(item.field), text: item.message }));
          return;
        }
        throw error;
      }
    });
    return saved;
  }

  async discard(): Promise<void> {
    const draft = this.draft;
    this.draft = null;
    this.#synced = null;
    this.#syncedKey = this.#synced === null ? null : connectionFieldsKey(this.form);
    if (draft === null) {
      return;
    }
    try {
      await api.delete(`/storage-target-drafts/${encodeURIComponent(draft.id)}`);
    } catch {
      return;
    }
  }

  diagnosticFor(field: string): string | null {
    const diagnostic = this.draft?.diagnostics.find((item) => item.severity === 'error' && item.field != null && fieldOf(item.field) === field);
    return diagnostic?.message ?? null;
  }

  private path(): string {
    if (this.draft === null) {
      throw new Error('The draft does not exist yet.');
    }
    return `/storage-target-drafts/${encodeURIComponent(this.draft.id)}`;
  }

  private fail(action: TargetAction, error: unknown): void {
    this.failure = { action, error: describeError(error, this.#t) };
  }

  private async run(action: TargetAction, work: () => Promise<void>): Promise<void> {
    if (this.busy !== null) {
      return;
    }
    this.busy = action;
    if (this.failure?.action === action || action === 'save' || action === 'checks' || (action === 'test' && this.failure?.action === 'sync')) {
      this.failure = null;
    }
    try {
      await work();
    } catch (error) {
      if (!(error instanceof ApiError && error.status === 404 && this.draft !== null)) {
        this.fail(action, error);
        return;
      }

      const hadSecrets = [...(this.draft?.secrets ?? []).filter((secret) => secret.set).map((secret) => secret.name), ...(this.draft?.storedSecrets ?? [])];
      this.#synced = null;
      this.#syncedKey = null;
      try {
        if (!(await this.sync())) {
          return;
        }
        if (hadSecrets.some((name) => !this.secretStored(name))) {
          this.failure = { action, error: { title: this.#t('addTarget.draftExpired'), code: '' } };
          return;
        }
        await work();
      } catch (again) {
        this.fail(action, again);
      }
    } finally {
      this.busy = null;
    }
  }
}
