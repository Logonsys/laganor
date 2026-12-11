import { ApiError } from './api/client';
import type { Job, JobList, JobOptions, PlanEvaluationRequest, SchedulePlan, SchedulePreview, Source } from './api/types';
import { api } from './app.svelte';
import { doneOf, runningOf, type OutcomeOf } from './actionResult';
import { describeError, errorOutcome, type ErrorText } from './errors';
import {
  coversFor,
  evaluationRequest,
  formOf,
  isDraftDirty,
  isFirstUse,
  newJobForm,
  objectiveFormOf,
  objectiveRequest,
  sameObjective,
  sameWindow,
  savePlan,
  scheduleRequest,
  stripJobPrefix,
  supportedKinds,
  toJobRequest,
  uniqueName,
  validateJob,
  validateObjective,
  validateWindow,
  windowFormOf,
  type FieldIssue,
  type JobCover,
  type JobDraft,
  type JobForm,
  type JobKind,
  type ObjectiveForm,
  type Translate,
  type WindowForm
} from './jobs';
import { Resource } from './resource.svelte';

export interface ShownIssue {
  field: string;
  text: string;
}

export interface FirstUseHint {
  current: SchedulePlan;
  log: SchedulePlan | null;
  differential: SchedulePlan | null;
}

export interface PreviewState {
  key: string;
  request: string;
  preview: SchedulePreview | null;
  error: ErrorText | null;
}

export const evaluateDelay = 400;
export const previewDelay = 300;

export class JobsPageState {
  readonly sourceId: string;
  readonly list = new Resource<JobList>();
  readonly options = new Resource<JobOptions>();
  drafts = $state<JobDraft[]>([]);
  selectedKey = $state<string | null>(null);
  windowForm = $state<WindowForm | null>(null);
  windowBase = $state<WindowForm | null>(null);
  objectiveForm = $state<ObjectiveForm>({ loss: '', downtime: '' });
  objectiveBase = $state<ObjectiveForm>({ loss: '', downtime: '' });
  sourceVersion = $state(0);
  liveSourceVersion = $state(0);
  pausedUntilUtc = $state<string | null>(null);
  plan = $state<SchedulePlan | null>(null);
  planning = $state(false);
  planError = $state<ErrorText | null>(null);
  planIssues = $state<{ key: string | null; issue: ShownIssue }[]>([]);
  hint = $state<FirstUseHint | null>(null);
  preview = $state<PreviewState | null>(null);
  saving = $state(false);
  saveError = $state<ErrorText | null>(null);
  serverIssues = $state<{ key: string; issue: ShownIssue }[]>([]);
  actionResult = $state<{ at: string; outcomeOf: OutcomeOf } | null>(null);
  busy = $state(false);
  busyAction = $state<'delete' | 'pause' | 'resume' | null>(null);
  savedNotice = $state(false);
  #t: Translate;
  #counter = 0;
  #evaluated = '';
  #evaluation = 0;
  #previewGeneration = 0;
  #hintFor = '';

  constructor(sourceId: string, t: Translate) {
    this.sourceId = sourceId;
    this.#t = t;
  }

  get path(): string {
    return `/sources/${encodeURIComponent(this.sourceId)}`;
  }

  get selected(): JobDraft | null {
    return this.drafts.find((draft) => draft.key === this.selectedKey) ?? this.drafts[0] ?? null;
  }

  get zone(): string {
    return this.list.data?.timeZone ?? 'UTC';
  }

  get dirty(): boolean {
    return (
      savePlan({
        drafts: this.drafts,
        window: { form: this.windowForm, base: this.windowBase },
        objective: { form: this.objectiveForm, base: this.objectiveBase }
      }).length > 0
    );
  }

  get kinds(): JobKind[] {
    return supportedKinds(this.options.data?.kinds ?? []);
  }

  covers(kind: JobKind): JobCover[] {
    return coversFor(this.options.data?.kinds ?? [], kind);
  }

  eligibleScope(kind: JobKind): boolean {
    return (this.options.data?.kinds.find((option) => option.kind === kind)?.eligibility ?? null) !== null;
  }

  clientIssues(draft: JobDraft): FieldIssue[] {
    return validateJob(draft.form, this.options.data?.units ?? null);
  }

  get windowIssues(): FieldIssue[] {
    return validateWindow(this.windowForm);
  }

  get objectiveIssues(): FieldIssue[] {
    return validateObjective(this.objectiveForm);
  }

  issueText(draft: JobDraft | null, field: string): string | null {
    if (draft !== null) {
      const local = this.clientIssues(draft).find((issue) => issue.field === field);
      if (local !== undefined) {
        return this.#t(local.key, local.params);
      }
      const server = this.serverIssues.find((entry) => entry.key === draft.key && entry.issue.field === field);
      if (server !== undefined) {
        return server.issue.text;
      }
      const planned = this.planIssues.find((entry) => entry.key === draft.key && entry.issue.field === field);
      return planned?.issue.text ?? null;
    }
    const local = [...this.windowIssues, ...this.objectiveIssues].find((issue) => issue.field === field || field.startsWith(`${issue.field}.`));
    if (local !== undefined) {
      return this.#t(local.key, local.params);
    }
    const server = this.serverIssues.find((entry) => entry.key === '' && (entry.issue.field === field || entry.issue.field.startsWith(`${field}.`)));
    return server?.issue.text ?? null;
  }

  otherIssues(draft: JobDraft, shown: readonly string[]): string[] {
    return [...this.serverIssues.filter((entry) => entry.key === draft.key), ...this.planIssues.filter((entry) => entry.key === draft.key)]
      .filter((entry) => !shown.some((field) => entry.issue.field === field || entry.issue.field.startsWith(`${field}.`) || entry.issue.field.startsWith(`${field}[`)))
      .map((entry) => entry.issue.text);
  }

  async load(): Promise<void> {
    await Promise.all([this.options.load(async () => (await api.get<JobOptions>(`${this.path}/job-options`)).data), this.reload()]);
  }

  async reload(): Promise<void> {
    await this.list.load(async () => (await api.get<JobList>(`${this.path}/jobs`)).data);
    const value = this.list.data;
    if (value !== null) {
      this.sync(value);
    }
  }

  sync(value: JobList): void {
    const next: JobDraft[] = [];
    for (const job of value.jobs) {
      const existing = this.drafts.find((draft) => draft.base?.id === job.id);
      if (existing === undefined) {
        next.push({ key: `job:${job.id}`, base: job, live: job, form: formOf(job), scheduleTouched: true });
      } else if (!isDraftDirty(existing)) {
        next.push({ ...existing, base: job, live: job, form: formOf(job) });
      } else {
        next.push({ ...existing, live: job, form: { ...existing.form, enabled: job.enabled } });
      }
    }
    for (const draft of this.drafts) {
      if (draft.base === null || (isDraftDirty(draft) && !value.jobs.some((job) => job.id === draft.base?.id))) {
        next.push(draft);
      }
    }
    this.drafts = next;
    if (this.selectedKey === null || !next.some((draft) => draft.key === this.selectedKey)) {
      this.selectedKey = next[0]?.key ?? null;
    }
    const windowBase = windowFormOf(value.window);
    const objectiveBase = objectiveFormOf(value.objective);
    const windowDirty = !sameWindow(this.windowForm, this.windowBase);
    const objectiveDirty = !sameObjective(this.objectiveForm, this.objectiveBase);
    if (!windowDirty) {
      this.windowForm = windowBase;
    }
    this.windowBase = windowBase;
    if (!objectiveDirty) {
      this.objectiveForm = objectiveBase;
    }
    this.objectiveBase = objectiveBase;
    if (!windowDirty && !objectiveDirty) {
      this.sourceVersion = value.sourceVersion;
    }
    this.liveSourceVersion = value.sourceVersion;
    this.pausedUntilUtc = value.pausedUntilUtc ?? null;
  }

  select(key: string): void {
    this.selectedKey = key;
  }

  update(key: string, patch: Partial<JobForm>, touchesSchedule = false): void {
    this.savedNotice = false;
    this.saveError = null;
    this.drafts = this.drafts.map((draft) =>
      draft.key === key ? { ...draft, form: { ...draft.form, ...patch }, scheduleTouched: draft.scheduleTouched || touchesSchedule } : draft
    );
    this.serverIssues = this.serverIssues.filter((entry) => entry.key !== key || !Object.keys(patch).some((name) => entry.issue.field.startsWith(fieldOf(name))));
  }

  replaceForm(key: string, form: JobForm, touchesSchedule = false): void {
    this.savedNotice = false;
    this.saveError = null;
    this.drafts = this.drafts.map((draft) => (draft.key === key ? { ...draft, form, scheduleTouched: draft.scheduleTouched || touchesSchedule } : draft));
  }

  setWindow(form: WindowForm | null): void {
    this.savedNotice = false;
    this.saveError = null;
    this.windowForm = form;
    this.serverIssues = this.serverIssues.filter((entry) => !(entry.key === '' && entry.issue.field.startsWith('window')));
  }

  setObjective(form: ObjectiveForm): void {
    this.savedNotice = false;
    this.saveError = null;
    this.objectiveForm = form;
    this.serverIssues = this.serverIssues.filter((entry) => !(entry.key === '' && entry.issue.field.startsWith('objective')));
  }

  #names(): string[] {
    return this.drafts.map((draft) => draft.form.name);
  }

  addJob(kind: JobKind = 'full'): string {
    const key = `new:${++this.#counter}`;
    const name = uniqueName(this.#t(`jobs.defaultName.${kind}`), this.#names());
    this.drafts = [...this.drafts, { key, base: null, live: null, form: newJobForm(kind, name, this.eligibleScope(kind), this.covers(kind)), scheduleTouched: false }];
    this.selectedKey = key;
    this.savedNotice = false;
    return key;
  }

  duplicate(key: string): string | null {
    const source = this.drafts.find((draft) => draft.key === key);
    if (source === undefined) {
      return null;
    }
    const copy = `new:${++this.#counter}`;
    const name = uniqueName(this.#t('jobs.copyName', { name: source.form.name.trim() }), this.#names());
    this.drafts = [...this.drafts, { key: copy, base: null, live: null, form: { ...$state.snapshot(source.form), name }, scheduleTouched: true }];
    this.selectedKey = copy;
    this.savedNotice = false;
    return copy;
  }

  async remove(key: string): Promise<boolean> {
    const draft = this.drafts.find((item) => item.key === key);
    if (draft === undefined) {
      return false;
    }
    const t = this.#t;
    const name = draft.form.name;
    const saved = draft.base !== null;
    this.actionResult = null;
    if (draft.base !== null) {
      this.busy = true;
      this.busyAction = 'delete';
      try {
        await api.delete(`${this.path}/jobs/${encodeURIComponent(draft.base.id)}`, { ifMatch: (draft.live ?? draft.base).version });
      } catch (error) {
        this.actionResult = { at: 'row', outcomeOf: errorOutcome(() => t('result.notDeleted'), error, t) };
        return false;
      } finally {
        this.busy = false;
        this.busyAction = null;
      }
    }
    this.actionResult = { at: 'row', outcomeOf: saved ? doneOf(() => t('result.deleted'), () => t('jobs.deleted', { name })) : doneOf(() => t('result.removed'), () => t('jobs.removedNew', { name })) };
    const index = this.drafts.findIndex((item) => item.key === key);
    this.drafts = this.drafts.filter((item) => item.key !== key);
    this.serverIssues = this.serverIssues.filter((entry) => entry.key !== key);
    if (this.selectedKey === key) {
      this.selectedKey = this.drafts[Math.min(index, this.drafts.length - 1)]?.key ?? null;
    }
    if (draft.base !== null) {
      await this.reload();
    }
    return true;
  }

  async setEnabled(key: string, enabled: boolean): Promise<void> {
    const draft = this.drafts.find((item) => item.key === key);
    if (draft === undefined) {
      return;
    }
    if (draft.base === null) {
      this.update(key, { enabled });
      return;
    }
    const t = this.#t;
    const name = draft.form.name;
    this.actionResult = { at: key, outcomeOf: runningOf(() => t('busy.saving')) };
    const live = draft.live ?? draft.base;
    try {
      const job = (await api.post<Job>(`${this.path}/jobs/${encodeURIComponent(draft.base.id)}/${enabled ? 'enable' : 'disable'}`, undefined, { ifMatch: live.version })).data;
      this.drafts = this.drafts.map((item) => {
        if (item.key !== key || item.base === null) {
          return item;
        }
        if (!isDraftDirty(item)) {
          return { ...item, base: job, live: job, form: formOf(job) };
        }
        const base = item.base.version === live.version && job.version === live.version + 1 ? { ...item.base, version: job.version, enabled: job.enabled } : item.base;
        return { ...item, base, live: job, form: { ...item.form, enabled: job.enabled } };
      });
      this.actionResult = { at: key, outcomeOf: doneOf(() => t(enabled ? 'result.switchedOn' : 'result.switchedOff'), () => t(enabled ? 'jobs.switchedOn' : 'jobs.switchedOff', { name })) };
    } catch (error) {
      this.actionResult = { at: key, outcomeOf: errorOutcome(() => t('result.notChanged'), error, t) };
      await this.reload();
    }
  }

  #acceptSource(source: Source): void {
    if (this.sourceVersion === this.liveSourceVersion && source.version === this.liveSourceVersion + 1) {
      this.sourceVersion = source.version;
    }
    this.liveSourceVersion = source.version;
    this.pausedUntilUtc = source.pausedUntilUtc ?? null;
  }

  async pause(untilUtc: Date, until: () => string): Promise<boolean> {
    const t = this.#t;
    this.actionResult = null;
    this.busy = true;
    this.busyAction = 'pause';
    try {
      const source = (await api.post<Source>(`${this.path}/pause`, { untilUtc: untilUtc.toISOString() }, { ifMatch: this.liveSourceVersion })).data;
      this.#acceptSource(source);
      this.actionResult = { at: 'row', outcomeOf: doneOf(() => t('jobs.pause.pausedTitle'), () => t('jobs.pause.pausedText', { until: until() })) };
      await this.reload();
      return true;
    } catch (error) {
      this.actionResult = { at: 'pause', outcomeOf: errorOutcome(() => t('jobs.pause.notPaused'), error, t) };
      return false;
    } finally {
      this.busy = false;
      this.busyAction = null;
    }
  }

  async resume(): Promise<void> {
    const t = this.#t;
    this.actionResult = null;
    this.busy = true;
    this.busyAction = 'resume';
    try {
      const source = (await api.delete<Source>(`${this.path}/pause`, { ifMatch: this.liveSourceVersion })).data;
      this.#acceptSource(source);
      this.actionResult = { at: 'row', outcomeOf: doneOf(() => t('jobs.pause.resumedTitle'), () => t('jobs.pause.resumedText')) };
      await this.reload();
    } catch (error) {
      this.actionResult = { at: 'row', outcomeOf: errorOutcome(() => t('jobs.pause.notResumed'), error, t) };
    } finally {
      this.busy = false;
      this.busyAction = null;
    }
  }

  get blocked(): boolean {
    return this.drafts.some((draft) => (draft.base === null || isDraftDirty(draft)) && this.clientIssues(draft).length > 0) || this.windowIssues.length > 0 || this.objectiveIssues.length > 0;
  }

  #fieldIssues(error: unknown, key: string, prefix = ''): boolean {
    if (!(error instanceof ApiError) || error.fieldErrors.length === 0) {
      return false;
    }
    this.serverIssues = [
      ...this.serverIssues.filter((entry) => entry.key !== key),
      ...error.fieldErrors.map((item) => ({ key, issue: { field: prefix + item.field, text: item.message !== '' ? item.message : item.code } }))
    ];
    return true;
  }

  async save(): Promise<boolean> {
    if (this.blocked) {
      const broken = this.drafts.find((draft) => (draft.base === null || isDraftDirty(draft)) && this.clientIssues(draft).length > 0);
      if (broken !== undefined) {
        this.selectedKey = broken.key;
      }
      this.saveError = { title: this.#t('jobs.save.fixFirst'), code: '' };
      return false;
    }
    const steps = savePlan({
      drafts: this.drafts,
      window: { form: this.windowForm, base: this.windowBase },
      objective: { form: this.objectiveForm, base: this.objectiveBase }
    });
    this.saving = true;
    this.saveError = null;
    this.serverIssues = [];
    this.savedNotice = false;
    try {
      for (const step of steps) {
        if (step.kind === 'window') {
          try {
            const source =
              step.window === null
                ? (await api.delete<Source>(`${this.path}/backup-window`, { ifMatch: this.sourceVersion })).data
                : (await api.put<Source>(`${this.path}/backup-window`, { days: step.window.days, from: step.window.from.trim(), to: step.window.to.trim() }, { ifMatch: this.sourceVersion })).data;
            this.sourceVersion = source.version;
            this.liveSourceVersion = source.version;
            this.windowBase = windowFormOf(source.window);
            this.windowForm = this.windowBase;
          } catch (error) {
            this.#fieldIssues(error, '');
            throw error;
          }
        } else if (step.kind === 'objective') {
          try {
            const source = (await api.put<Source>(`${this.path}/objective`, objectiveRequest(step.objective), { ifMatch: this.sourceVersion })).data;
            this.sourceVersion = source.version;
            this.liveSourceVersion = source.version;
            this.objectiveBase = objectiveFormOf(source.objective);
            this.objectiveForm = this.objectiveBase;
          } catch (error) {
            this.#fieldIssues(error, '');
            throw error;
          }
        } else {
          const draft = this.drafts.find((item) => item.key === step.key);
          if (draft === undefined) {
            continue;
          }
          try {
            const job =
              step.kind === 'update' && draft.base !== null
                ? (await api.put<Job>(`${this.path}/jobs/${encodeURIComponent(draft.base.id)}`, toJobRequest(draft.form), { ifMatch: draft.base.version })).data
                : (await api.post<Job>(`${this.path}/jobs`, toJobRequest(draft.form))).data;
            this.drafts = this.drafts.map((item) => (item.key === step.key ? { ...item, base: job, live: job, form: formOf(job), scheduleTouched: true } : item));
          } catch (error) {
            this.selectedKey = step.key;
            this.#fieldIssues(error, step.key);
            throw error;
          }
        }
      }
      this.savedNotice = steps.length > 0;
      await this.reload();
      return true;
    } catch (error) {
      this.saveError = this.#saveError(error);
      return false;
    } finally {
      this.saving = false;
    }
  }

  #saveError(error: unknown): ErrorText {
    if (error instanceof ApiError && error.status === 412) {
      return { title: this.#t('jobs.save.conflict'), code: error.code };
    }
    if (error instanceof ApiError && error.fieldErrors.length > 0) {
      return { title: this.#t('jobs.save.fieldErrors'), code: error.code };
    }
    return describeError(error, this.#t);
  }

  async discard(): Promise<void> {
    this.drafts = this.drafts.filter((draft) => draft.base !== null).map((draft) => ({ ...draft, base: draft.live ?? draft.base, form: formOf((draft.live ?? draft.base) as Job) }));
    this.windowForm = this.windowBase;
    this.objectiveForm = this.objectiveBase;
    this.sourceVersion = this.liveSourceVersion;
    this.serverIssues = [];
    this.saveError = null;
    this.savedNotice = false;
    if (!this.drafts.some((draft) => draft.key === this.selectedKey)) {
      this.selectedKey = this.drafts[0]?.key ?? null;
    }
    await this.reload();
  }

  evaluationKey(): string | null {
    if (this.list.data === null) {
      return null;
    }
    if (this.drafts.some((draft) => this.clientIssues(draft).some((issue) => issue.field !== 'name')) || this.objectiveIssues.length > 0) {
      return null;
    }
    return JSON.stringify(this.#evaluationRequest());
  }

  #evaluationRequest(): PlanEvaluationRequest {
    return evaluationRequest(
      this.drafts.map((draft) => ({ base: draft.base, form: draft.form.name.trim() === '' ? { ...draft.form, name: draft.base?.name ?? 'job' } : draft.form })),
      this.windowForm,
      this.objectiveForm
    );
  }

  async evaluate(key: string): Promise<void> {
    if (key === this.#evaluated) {
      return;
    }
    const generation = ++this.#evaluation;
    const keys = this.drafts.map((draft) => draft.key);
    this.planning = true;
    try {
      const plan = (await api.post<SchedulePlan>(`${this.path}/schedule-plan/evaluate`, JSON.parse(key) as PlanEvaluationRequest)).data;
      if (generation === this.#evaluation) {
        this.plan = plan;
        this.planError = null;
        this.planIssues = [];
        this.#evaluated = key;
      }
    } catch (error) {
      if (generation === this.#evaluation) {
        this.planError = describeError(error, this.#t);
        this.planIssues =
          error instanceof ApiError
            ? error.fieldErrors.map((item) => {
                const stripped = stripJobPrefix(item.field);
                return { key: stripped.index === null ? null : (keys[stripped.index] ?? null), issue: { field: stripped.field, text: item.message !== '' ? item.message : item.code } };
              })
            : [];
      }
    } finally {
      if (generation === this.#evaluation) {
        this.planning = false;
      }
    }
  }

  invalidatePlan(): void {
    this.#evaluated = '';
    this.#evaluation++;
  }

  previewKey(): { key: string; request: string } | null {
    const draft = this.selected;
    if (draft === null) {
      return null;
    }
    const issues = this.clientIssues(draft).filter((issue) => issue.field.startsWith('schedule.'));
    if (issues.length > 0) {
      return null;
    }
    return { key: draft.key, request: JSON.stringify(scheduleRequest(draft.form)) };
  }

  async loadPreview(key: string, request: string): Promise<void> {
    if (this.preview?.key === key && this.preview.request === request && this.preview.preview !== null) {
      return;
    }
    const generation = ++this.#previewGeneration;
    try {
      const preview = (await api.post<SchedulePreview>('/schedules/preview', { schedule: JSON.parse(request) as unknown, count: 3 })).data;
      if (generation === this.#previewGeneration) {
        this.preview = { key, request, preview, error: null };
      }
    } catch (error) {
      if (generation === this.#previewGeneration) {
        this.preview = { key, request, preview: null, error: describeError(error, this.#t) };
      }
    }
  }

  async loadHint(): Promise<void> {
    const value = this.list.data;
    const options = this.options.data;
    if (value === null || options === null || !isFirstUse(value.jobs)) {
      this.hint = null;
      this.#hintFor = '';
      return;
    }
    const saved = value.jobs.map((job) => ({ base: job, form: formOf(job) }));
    const signature = JSON.stringify([saved.map((item) => item.form), value.window, value.objective, options.kinds.map((kind) => kind.supported)]);
    if (signature === this.#hintFor) {
      return;
    }
    this.#hintFor = signature;
    const evaluateWith = async (kind: JobKind | null): Promise<SchedulePlan | null> => {
      if (kind !== null && !supportedKinds(options.kinds).includes(kind)) {
        return null;
      }
      const extra = kind === null ? [] : [{ base: null, form: newJobForm(kind, this.#t(`jobs.defaultName.${kind}`), this.eligibleScope(kind), coversFor(options.kinds, kind)) }];
      const request = evaluationRequest([...saved, ...extra], windowFormOf(value.window), objectiveFormOf(value.objective));
      return (await api.post<SchedulePlan>(`${this.path}/schedule-plan/evaluate`, request)).data;
    };
    try {
      const [current, log, differential] = await Promise.all([evaluateWith(null), evaluateWith('log'), evaluateWith('differential')]);
      this.hint = current === null ? null : { current, log, differential };
    } catch {
      this.hint = null;
      this.#hintFor = '';
    }
  }
}

function fieldOf(name: string): string {
  switch (name) {
    case 'repeat':
    case 'days':
    case 'at':
    case 'interval':
    case 'cron':
      return 'schedule';
    case 'scope':
    case 'databases':
      return 'scope';
    case 'retryAttempts':
    case 'retryDelay':
      return 'retry';
    case 'onlyInWindow':
    case 'verifyAfterBackup':
    case 'fullWhenChainBroken':
    case 'runMissedStart':
    case 'copyOnly':
      return 'rules';
    case 'alertAfter':
      return 'alertAfter';
    case 'stopAfter':
      return 'stopAfter';
    default:
      return name;
  }
}
