import { doneOf, failedOf, runningOf, type OutcomeOf } from './actionResult';
import { api } from './app.svelte';
import type { DrillPlan, DrillReport, DrillRun, Operation, Page } from './api/types';
import { drillFormOf, drillRequestOf, isDrillDirty, type DrillForm } from './drill';
import { describeError, errorOutcome } from './errors';
import { waitForOperation } from './operations';
import { Resource } from './resource.svelte';
import { issueFor, issuesFromError, type FieldIssue } from './setup';

type Translate = (key: string, params?: Record<string, string | number>) => string;
type Plural = (key: string, count: number, params?: Record<string, string | number>) => string;

export const drillHistoryLimit = 20;

export class DrillPageState {
  readonly plan = new Resource<DrillPlan>();
  readonly runs = new Resource<Page<DrillRun>>();
  readonly report = new Resource<DrillReport>();
  form = $state<DrillForm | null>(null);
  issues = $state<FieldIssue[]>([]);
  saving = $state(false);
  starting = $state(false);
  saveResult = $state<OutcomeOf | null>(null);
  runResult = $state<OutcomeOf | null>(null);
  watching = $state<string | null>(null);
  #etag: string | null = null;
  readonly #id: () => string;
  readonly #t: Translate;
  readonly #plural: Plural;

  constructor(id: () => string, t: Translate, plural: Plural) {
    this.#id = id;
    this.#t = t;
    this.#plural = plural;
  }

  get path(): string {
    return `/sources/${encodeURIComponent(this.#id())}`;
  }

  get dirty(): boolean {
    const plan = this.plan.data;
    return plan !== null && this.form !== null && isDrillDirty(this.form, plan);
  }

  issue(field: string): string | null {
    return issueFor(this.issues, field);
  }

  async load(): Promise<void> {
    await Promise.all([this.loadPlan(), this.loadRuns()]);
    const running = this.plan.data?.runningOperationId;
    if (running != null && this.watching === null) {
      void this.#follow(running);
    }
  }

  async loadPlan(): Promise<void> {
    const keep = this.dirty;
    await this.plan.load(async () => {
      const response = await api.get<DrillPlan>(`${this.path}/drill`);
      this.#etag = response.etag;
      return response.data;
    });
    if (this.plan.data !== null && (this.form === null || !keep)) {
      this.form = drillFormOf(this.plan.data);
    }
  }

  async loadRuns(): Promise<void> {
    await this.runs.load(async () => (await api.page<DrillRun>(`${this.path}/drills`, { limit: drillHistoryLimit })).data);
  }

  async loadReport(runId: number): Promise<void> {
    await this.report.load(async () => (await api.get<DrillReport>(`${this.path}/drills/${runId}`)).data);
  }

  update(patch: Partial<DrillForm>): void {
    if (this.form !== null) {
      this.form = { ...this.form, ...patch };
      this.saveResult = null;
    }
  }

  discard(): void {
    if (this.plan.data !== null) {
      this.form = drillFormOf(this.plan.data);
      this.issues = [];
      this.saveResult = null;
    }
  }

  async save(): Promise<boolean> {
    if (this.form === null || this.saving) {
      return false;
    }
    this.saving = true;
    this.issues = [];
    this.saveResult = null;
    const t = this.#t;
    try {
      const response = await api.put<DrillPlan>(`${this.path}/drill`, drillRequestOf(this.form), { ifMatch: this.#etag });
      this.#etag = response.etag;
      this.plan.data = response.data;
      this.form = drillFormOf(response.data);
      const enabled = response.data.enabled;
      this.saveResult = doneOf(() => t('result.saved'), () => (enabled ? t('drill.saved.on') : t('drill.saved.off')));
      return true;
    } catch (error) {
      this.issues = issuesFromError(error);
      this.saveResult = this.issues.length > 0 ? failedOf(() => t('result.notSaved'), () => t('result.fixFields')) : errorOutcome(() => t('result.notSaved'), error, t);
      return false;
    } finally {
      this.saving = false;
    }
  }

  async start(): Promise<void> {
    if (this.starting || this.watching !== null) {
      return;
    }
    this.starting = true;
    const t = this.#t;
    try {
      const operation = (await api.post<Operation>(`${this.path}/drills`)).data;
      void this.#follow(operation.id);
    } catch (error) {
      this.runResult = errorOutcome(() => t('drill.result.notStarted'), error, t);
    } finally {
      this.starting = false;
    }
  }

  async #follow(operationId: string): Promise<void> {
    const t = this.#t;
    const plural = this.#plural;
    this.watching = operationId;
    this.runResult = runningOf(() => t('drill.result.running'), () => t('drill.result.runningText'));
    try {
      const finished = await waitForOperation(operationId);
      const result = (finished.result ?? null) as { drillRunId?: number; databases?: number; passed?: number } | null;
      const passed = result?.passed ?? 0;
      const total = result?.databases ?? 0;
      const reason = finished.errorMessage ?? null;
      if (finished.state === 'succeeded') {
        this.runResult = doneOf(() => t('drill.result.passed'), () => plural('drill.result.passedText', total, { passed }));
      } else if (finished.state === 'completed-with-errors') {
        this.runResult = failedOf(() => t('drill.result.partial'), () => plural('drill.result.partialText', total, { passed }), null, finished.errorCode ?? null);
      } else if (finished.state === 'cancelled') {
        this.runResult = failedOf(() => t('drill.result.cancelled'), () => t('drill.result.cancelledText'));
      } else {
        this.runResult = failedOf(() => t('drill.result.failed'), () => reason ?? t('drill.result.failedText'), null, finished.errorCode ?? null);
      }
    } catch (error) {
      this.runResult = failedOf(() => t('drill.result.unknown'), () => describeError(error, t).title);
    } finally {
      this.watching = null;
      await Promise.all([this.loadPlan(), this.loadRuns()]);
    }
  }
}
