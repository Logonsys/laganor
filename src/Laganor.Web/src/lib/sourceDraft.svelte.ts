import { api } from './app.svelte';
import { ApiError } from './api/client';
import type {
  DraftConnectionTest,
  DraftDatabases,
  DraftProvisionResult,
  Engine,
  Operation,
  PreflightCheck,
  Source,
  SourceDraft,
  SourceDraftRequest,
  StagingFacts,
  StagingFix,
  StagingFixResult,
  StagingShareScript,
  StagingShareTest
} from './api/types';
import { describeError, type ErrorText } from './errors';
import { pollInterval, waitForOperation } from './operations';
import { emptyForm, fixableCheck, formFromDraft, passwordChoiceIssues, shareFolderFor, shareFormOf, snapshot, toRequest, withEngine, type ShareAccount, type SourceForm } from './sourceForm';
import type { FieldIssue } from './setup';

export type DraftAction = 'sync' | 'test' | 'databases' | 'staging' | 'checks' | 'acknowledge' | 'fix' | 'apply' | 'script' | 'share' | 'shareScript' | 'provision' | 'save' | 'discard';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export const fieldMap: Record<string, string> = {
  engine: 'engine',
  name: 'name',
  id: 'identifier',
  'connection.host': 'host',
  'connection.port': 'port',
  'connection.userName': 'userName',
  password: 'password',
  signIn: 'signIn',
  certificateAuthorityPath: 'certificateAuthorityPath',
  stagingDirectory: 'stagingAgent',
  serverStagingDirectory: 'stagingServer',
  'stagingShare.host': 'shareHost',
  'stagingShare.share': 'shareName',
  'stagingShare.serverRoot': 'shareRoot',
  'stagingShare.userName': 'shareUser',
  'stagingShare.port': 'sharePort'
};

export { pollInterval };

export function connectionKey(form: SourceForm): string {
  return JSON.stringify([form.engine, form.host.trim(), form.port.trim(), form.signIn, form.userName.trim(), form.encrypt, form.acceptUnverified, form.certificateAuthorityPath.trim()]);
}

export class SourceDraftState {
  form = $state<SourceForm>(emptyForm(null));
  draft = $state<SourceDraft | null>(null);
  test = $state<DraftConnectionTest | null>(null);
  databases = $state<DraftDatabases | null>(null);
  staging = $state<StagingFacts | null>(null);
  fix = $state<StagingFix | null>(null);
  fixLayout = $state<string | null>(null);
  applied = $state<StagingFixResult | null>(null);
  busy = $state<DraftAction | null>(null);
  issues = $state<FieldIssue[]>([]);
  failure = $state<{ action: DraftAction; error: ErrorText } | null>(null);
  showCommands = $state(false);
  shareTest = $state<StagingShareTest | null>(null);
  shareScript = $state<StagingShareScript | null>(null);
  provisioned = $state<DraftProvisionResult | null>(null);
  #synced: string | null = null;
  #t: Translate;
  #engines: () => readonly Engine[];

  constructor(engines: () => readonly Engine[], t: Translate) {
    this.#engines = engines;
    this.#t = t;
  }

  get engine(): Engine | null {
    return this.#engines().find((engine) => engine.id === this.form.engine) ?? null;
  }

  get passwordStored(): boolean {
    return (this.draft?.passwordSet ?? false) || (this.draft?.passwordStored ?? false);
  }

  get editing(): string | null {
    return this.draft?.editsSourceId ?? null;
  }

  async open(sourceId: string): Promise<boolean> {
    let opened = false;
    await this.run('sync', async () => {
      this.draft = (await api.post<SourceDraft>('/source-drafts', { fromSourceId: sourceId })).data;
      this.form = formFromDraft(this.draft);
      this.#synced = snapshot({ ...this.request(), password: null });
      opened = true;
    });
    return opened;
  }

  get checks(): PreflightCheck[] {
    return this.draft?.checks?.result.checks ?? [];
  }

  get fixable(): PreflightCheck | null {
    return this.draft?.checks?.current ? fixableCheck(this.checks, this.engine, this.form) : null;
  }

  start(engine: Engine | null): void {
    this.form = engine === null ? emptyForm(null) : withEngine(this.form.engine === '' ? this.form : emptyForm(null), engine);
  }

  chooseEngine(engine: Engine): void {
    this.form = withEngine(this.form, engine);
    this.resetConnectionResults();
  }

  resetConnectionResults(): void {
    this.test = null;
    this.databases = null;
    this.staging = null;
    this.fix = null;
    this.fixLayout = null;
    this.applied = null;
    this.shareTest = null;
    this.shareScript = null;
  }

  request(): SourceDraftRequest {
    return toRequest(this.form, this.engine, this.databases?.databases ?? []);
  }

  async sync(): Promise<boolean> {
    const local = passwordChoiceIssues(this.form, this.draft?.passwordReference, this.#t);
    if (local.length > 0) {
      this.issues = local;
      return false;
    }
    const request = this.request();
    const key = snapshot({ ...request, password: null });
    const hasPassword = request.password !== undefined && request.password !== null;
    if (this.draft !== null && key === this.#synced && !hasPassword) {
      return true;
    }
    this.issues = [];
    try {
      this.draft =
        this.draft === null
          ? (await api.post<SourceDraft>('/source-drafts', request)).data
          : (await api.put<SourceDraft>(`/source-drafts/${encodeURIComponent(this.draft.id)}`, request)).data;
      this.#synced = key;
      if (hasPassword) {
        this.form = { ...this.form, password: '' };
      }
      return true;
    } catch (error) {
      if (error instanceof ApiError && error.status === 404 && this.draft !== null) {
        const edits = this.draft.editsSourceId ?? null;
        this.draft = edits === null ? null : (await api.post<SourceDraft>('/source-drafts', { fromSourceId: edits })).data;
        this.#synced = null;
        return await this.sync();
      }
      this.issues = error instanceof ApiError ? error.fieldErrors.map((item) => ({ field: fieldMap[item.field] ?? item.field, text: item.message })) : [];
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
      this.test = (await api.post<DraftConnectionTest>(`${this.path()}/test-connection`)).data;
      if (this.test.success) {
        await Promise.all([this.loadDatabases(), this.loadStaging()]);
      }
    });
  }

  async loadDatabases(): Promise<void> {
    if (this.draft === null) {
      return;
    }
    this.databases = (await api.get<DraftDatabases>(`${this.path()}/databases`)).data;
  }

  async loadStaging(): Promise<void> {
    if (this.draft === null) {
      return;
    }
    const facts = (await api.get<StagingFacts>(`${this.path()}/staging`)).data;
    this.staging = facts;
    if (facts.required && !this.form.stagingEdited && facts.shareRecommended && facts.suggestedShare != null) {
      const share = shareFormOf(facts.suggestedShare);
      this.form = { ...this.form, stagingAccess: 'share', stagingAgent: '', share, stagingServer: shareFolderFor(share.root, this.draft.effectiveId) };
    } else if (facts.required && !this.form.stagingEdited && facts.suggestedAgentDirectory != null) {
      const agent = facts.suggestedAgentDirectory === facts.defaultStagingDirectory ? '' : facts.suggestedAgentDirectory;
      this.form = { ...this.form, stagingAgent: agent, stagingServer: facts.suggestedServerDirectory ?? '' };
    }
  }

  useShare(on: boolean): void {
    const facts = this.staging;
    if (on) {
      const share = this.form.share.host === '' ? shareFormOf(facts?.suggestedShare) : this.form.share;
      const folder = this.form.stagingServer.trim() === '' || !this.form.stagingServer.startsWith(share.root) ? shareFolderFor(share.root, this.draft?.effectiveId ?? this.form.identifier) : this.form.stagingServer;
      this.form = { ...this.form, stagingAccess: 'share', share, stagingAgent: '', stagingServer: folder, stagingEdited: true };
    } else {
      this.form = { ...this.form, stagingAccess: 'folder', stagingServer: facts?.suggestedServerDirectory ?? '', stagingEdited: true };
    }
    this.shareTest = null;
    this.shareScript = null;
  }

  async testShare(quiet = false): Promise<boolean> {
    let success = false;
    const work = async (): Promise<void> => {
      if (!(await this.sync())) {
        return;
      }
      this.shareTest = (await api.post<StagingShareTest>(`${this.path()}/staging-share/test`)).data;
      success = this.shareTest.success;
      if (success && this.draft !== null) {
        this.draft = (await api.get<SourceDraft>(this.path())).data;
        this.form = { ...this.form, share: { ...this.form.share, passwordStored: this.draft.stagingShare?.passwordStored ?? this.form.share.passwordStored, password: '' } };
      }
    };
    if (quiet) {
      if (this.busy === null) {
        try {
          await work();
        } catch {
          success = false;
        }
      }
      return success;
    }
    await this.run('share', work);
    return success;
  }

  async provision(request: { adminUserName: string; adminPassword: string; loginName: string | null }): Promise<DraftProvisionResult | null> {
    let result: DraftProvisionResult | null = null;
    await this.run('provision', async () => {
      if (!(await this.sync())) {
        return;
      }
      result = (await api.post<DraftProvisionResult>(`${this.path()}/provision`, request)).data;
      this.provisioned = result;
      this.draft = result.draft;
      this.form = { ...this.form, signIn: 'password', userName: result.loginName, password: '', secret: { ...this.form.secret, mode: 'stored' } };
      this.#synced = snapshot({ ...this.request(), password: null });
    });
    if (result !== null) {
      this.busy = null;
      await this.testConnection();
    }
    return result;
  }

  async createShareScript(account: ShareAccount): Promise<StagingShareScript | null> {
    let created: StagingShareScript | null = null;
    await this.run('shareScript', async () => {
      if (!(await this.sync())) {
        return;
      }
      created = (await api.post<StagingShareScript>(`${this.path()}/staging-share/script`, { mode: account })).data;
      this.shareScript = created;
      this.shareTest = null;
      this.draft = (await api.get<SourceDraft>(this.path())).data;
      this.form = { ...this.form, share: { ...shareFormOf(this.draft.stagingShare), account }, stagingServer: this.draft.serverStagingDirectory ?? this.form.stagingServer, stagingEdited: true };
      this.#synced = snapshot({ ...this.request(), password: null });
    });
    return created;
  }

  async runChecks(): Promise<void> {
    await this.run('checks', async () => {
      if (!(await this.sync())) {
        return;
      }
      this.fix = null;
      this.showCommands = false;
      const operation = (await api.post<Operation>(`${this.path()}/preflight`)).data;
      await waitForOperation(operation.id);
      this.draft = (await api.get<SourceDraft>(this.path())).data;
      if (this.fixable !== null) {
        await this.loadFix(this.fixLayout);
      }
    });
  }

  async refreshTexts(): Promise<void> {
    if (this.draft === null || this.busy !== null) {
      return;
    }
    try {
      this.draft = (await api.get<SourceDraft>(this.path())).data;
      await Promise.all([this.databases === null ? Promise.resolve() : this.loadDatabases(), this.fix === null ? Promise.resolve() : this.loadFix(this.fixLayout)]);
    } catch {
      return;
    }
  }

  async acknowledge(check: PreflightCheck): Promise<void> {
    await this.run('acknowledge', async () => {
      this.draft = (await api.post<SourceDraft>(`${this.path()}/acknowledgements`, { kind: check.kind, finding: check.finding })).data;
    });
  }

  async loadFix(layout: string | null = null): Promise<void> {
    this.fix = (await api.get<StagingFix>(`${this.path()}/staging-fix`, { query: { layout } })).data;
    this.fixLayout = this.fix.layout ?? null;
  }

  async chooseLayout(layout: string): Promise<void> {
    await this.run('fix', async () => {
      this.applied = null;
      await this.loadFix(layout);
    });
  }

  usePaths(): void {
    const paths = this.fix?.paths;
    if (paths == null) {
      return;
    }
    const agent = paths.agentDirectory === this.staging?.defaultStagingDirectory ? '' : paths.agentDirectory;
    this.form = { ...this.form, stagingAgent: agent, stagingServer: paths.serverDirectory ?? '', stagingEdited: true };
  }

  async applyFix(): Promise<void> {
    let ok = false;
    await this.run('apply', async () => {
      const result = (await api.post<StagingFixResult>(`${this.path()}/staging-fix/apply`, undefined, { query: { layout: this.fixLayout } })).data;
      this.applied = result;
      this.draft = result.draft;
      this.form = { ...this.form, stagingAgent: result.draft.stagingDirectory, stagingServer: result.draft.serverStagingDirectory ?? '', stagingEdited: true };
      this.#synced = snapshot({ ...this.request(), password: null });
      ok = true;
    });
    if (ok) {
      await this.runChecks();
    }
  }

  async script(part: 'agent' | 'server'): Promise<{ name: string; text: string } | null> {
    let file: { name: string; text: string } | null = null;
    await this.run('script', async () => {
      const response = await api.get<string>(`${this.path()}/staging-fix/script`, { text: true, query: { part, layout: this.fixLayout } });
      const extension = this.fix?.[part === 'server' ? 'serverShell' : 'shell'] === 'posix' ? 'sh' : 'ps1';
      file = { name: `laganor-staging-${this.draft?.effectiveId ?? 'source'}${part === 'server' ? '-server' : ''}.${extension}`, text: response.data };
    });
    return file;
  }

  async save(enable: boolean): Promise<Source | null> {
    let saved: Source | null = null;
    await this.run('save', async () => {
      if (!(await this.sync())) {
        return;
      }
      try {
        saved = (await api.post<Source>(`${this.path()}/save`, this.editing === null ? { enable } : {})).data;
        this.draft = null;
        this.#synced = null;
      } catch (error) {
        if (error instanceof ApiError && error.fieldErrors.length > 0) {
          this.issues = error.fieldErrors.map((item) => ({ field: fieldMap[item.field] ?? item.field, text: item.message }));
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
    if (draft === null) {
      return;
    }
    try {
      await api.delete(`/source-drafts/${encodeURIComponent(draft.id)}`);
    } catch {
      return;
    }
  }

  private path(): string {
    if (this.draft === null) {
      throw new Error('The draft does not exist yet.');
    }
    return `/source-drafts/${encodeURIComponent(this.draft.id)}`;
  }

  private fail(action: DraftAction, error: unknown): void {
    this.failure = { action, error: describeError(error, this.#t) };
  }

  private async run(action: DraftAction, work: () => Promise<void>): Promise<void> {
    if (this.busy !== null) {
      return;
    }
    this.busy = action;
    if (this.failure?.action === action || action === 'save' || action === 'checks') {
      this.failure = null;
    }
    try {
      await work();
    } catch (error) {
      if (!(error instanceof ApiError && error.status === 404 && this.draft !== null)) {
        this.fail(action, error);
        return;
      }

      const hadPassword = this.passwordStored;
      this.#synced = null;
      try {
        if (!(await this.sync())) {
          return;
        }
        if (hadPassword && !this.passwordStored) {
          this.failure = { action, error: { title: this.#t('addSource.draftExpired'), code: '' } };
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

