import type { OutcomeOf } from './actionResult';
import { api } from './app.svelte';
import type { Operation, RestoreDatabase, RestoreEvaluation, RestoreOptions, RestoreTimeline } from './api/types';
import type { ShellData } from './data.svelte';
import { describeError, type ErrorText } from './errors';
import { Resource } from './resource.svelte';
import { defaultName, formatUtcInput, requestKey, requestOf, type RestoreForm } from './restore';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export const evaluateDelay = 400;

export interface RestorePreset {
  database: string | null;
  backup: string | null;
}

export function emptyForm(): RestoreForm {
  return {
    database: '',
    point: 'latest',
    time: '',
    backup: '',
    readFrom: '',
    targetSourceId: '',
    mode: 'new-database',
    newName: '',
    nameEdited: false,
    placement: 'server-default',
    dataFolder: '',
    logFolder: '',
    check: false,
    leaveRestoring: false,
    drill: false,
    notify: true
  };
}

export class RestorePageState {
  readonly sourceId: string;
  readonly options = new Resource<RestoreOptions>();
  readonly timeline = new Resource<RestoreTimeline>();
  form = $state<RestoreForm>(emptyForm());
  evaluation = $state<RestoreEvaluation | null>(null);
  evaluatedKey = $state<string | null>(null);
  evaluating = $state(false);
  evaluationError = $state<ErrorText | null>(null);
  acknowledged = $state<string[]>([]);
  confirmation = $state('');
  keyImportOf = $state<OutcomeOf | null>(null);
  starting = $state(false);
  startError = $state<ErrorText | null>(null);
  operationId = $state<string | null>(null);
  #preset: RestorePreset;
  #data: ShellData;
  #t: Translate;
  #now: () => Date;
  #generation = 0;

  constructor(sourceId: string, preset: RestorePreset, data: ShellData, t: Translate, now: () => Date = () => new Date()) {
    this.sourceId = sourceId;
    this.#preset = preset;
    this.#data = data;
    this.#t = t;
    this.#now = now;
  }

  get path(): string {
    return `/sources/${encodeURIComponent(this.sourceId)}`;
  }

  get database(): RestoreDatabase | null {
    return this.options.data?.databases.find((database) => database.name === this.form.database) ?? null;
  }

  get key(): string {
    return requestKey(this.form);
  }

  get current(): boolean {
    return this.evaluation !== null && this.evaluatedKey === this.key;
  }

  get started(): boolean {
    return this.operationId !== null;
  }

  async load(): Promise<void> {
    await this.options.load(async () => (await api.get<RestoreOptions>(`${this.path}/restore/options`)).data);
    const options = this.options.data;
    if (options === null || this.form.database !== '') {
      return;
    }
    const byBackup = this.#preset.backup === null ? null : options.databases.find((database) => database.backups.some((backup) => backup.artifactId === this.#preset.backup));
    const chosen = byBackup ?? options.databases.find((database) => database.name === this.#preset.database) ?? options.databases[0] ?? null;
    if (chosen === null) {
      return;
    }
    this.selectDatabase(chosen.name);
    if (byBackup !== null && this.#preset.backup !== null) {
      this.update({ point: 'backup', backup: this.#preset.backup });
    }
  }

  selectDatabase(name: string): void {
    const capabilities = this.options.data?.capabilities ?? null;
    this.form = {
      ...emptyForm(),
      database: name,
      newName: defaultName(name, this.#now()),
      targetSourceId: this.form.targetSourceId,
      check: capabilities?.consistencyCheck ?? false,
      placement: capabilities?.filePlacements[0] ?? 'server-default'
    };
    this.acknowledged = [];
    this.confirmation = '';
    void this.loadTimeline();
  }

  update(patch: Partial<RestoreForm>): void {
    const next = { ...this.form, ...patch };
    if (patch.point === 'time' && next.time === '') {
      const latest = this.database?.latestUtc ?? this.evaluation?.latestUtc ?? null;
      next.time = formatUtcInput(latest);
    }
    if (patch.point === 'backup' && next.backup === '') {
      next.backup = this.database?.backups[0]?.artifactId ?? '';
    }
    if (patch.mode === 'replace') {
      next.drill = false;
    }
    if (patch.leaveRestoring === true) {
      next.check = false;
      next.drill = false;
    }
    if (patch.drill === true) {
      next.leaveRestoring = false;
    }
    this.form = next;
    if (patch.mode !== undefined || patch.targetSourceId !== undefined || patch.database !== undefined) {
      this.confirmation = '';
    }
  }

  async loadTimeline(): Promise<void> {
    const database = this.form.database;
    if (database === '') {
      return;
    }
    this.timeline.reset();
    await this.timeline.load(async () => (await api.get<RestoreTimeline>(`${this.path}/restore/timeline`, { query: { database } })).data);
  }

  evaluationKey(): string | null {
    if (this.form.database === '' || this.options.data === null || this.started) {
      return null;
    }
    const key = this.key;
    return key === this.evaluatedKey ? null : key;
  }

  async evaluate(key: string): Promise<void> {
    if (key !== this.key) {
      return;
    }
    const generation = ++this.#generation;
    this.evaluating = true;
    try {
      const result = (await api.post<RestoreEvaluation>(`${this.path}/restore/evaluate`, requestOf(this.form))).data;
      if (generation === this.#generation) {
        this.evaluation = result;
        this.evaluatedKey = key;
        this.evaluationError = null;
        this.acknowledged = this.acknowledged.filter((code) => result.acknowledgementsNeeded.includes(code));
      }
    } catch (error) {
      if (generation === this.#generation) {
        this.evaluationError = describeError(error, this.#t);
        this.evaluatedKey = key;
      }
    } finally {
      if (generation === this.#generation) {
        this.evaluating = false;
      }
    }
  }

  async reevaluate(): Promise<void> {
    this.evaluatedKey = null;
    await this.evaluate(this.key);
  }

  acknowledge(code: string, on: boolean): void {
    this.acknowledged = on ? [...this.acknowledged.filter((item) => item !== code), code] : this.acknowledged.filter((item) => item !== code);
  }

  async start(): Promise<void> {
    this.starting = true;
    this.startError = null;
    try {
      const body = { ...requestOf(this.form), notify: this.form.notify, confirmation: this.evaluation?.confirmationNeeded == null ? null : this.confirmation, acknowledged: [...this.acknowledged] };
      const operation = (await api.post<Operation>(`${this.path}/restores`, body)).data;
      this.operationId = operation.id;
      await this.#data.loadOperations();
    } catch (error) {
      this.startError = describeError(error, this.#t);
      await this.reevaluate();
    } finally {
      this.starting = false;
    }
  }

  restart(): void {
    this.operationId = null;
    this.startError = null;
    this.acknowledged = [];
    this.confirmation = '';
    this.evaluatedKey = null;
    this.evaluation = null;
    const name = this.form.database;
    this.form = { ...this.form, newName: this.form.nameEdited ? this.form.newName : defaultName(name, this.#now()) };
    void this.loadTimeline();
  }
}
