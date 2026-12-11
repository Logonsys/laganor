import { doneOf, runningOf, type OutcomeOf } from './actionResult';
import { api } from './app.svelte';
import type { BackupGroup, Operation, Page, Source, SourceChecks, SourceProtection } from './api/types';
import { backupBlockers, jobUnusual, unusual, type Blocker, type Unusual } from './backups';
import type { ShellData } from './data.svelte';
import { describeError, errorOutcome, type ErrorText } from './errors';
import { checksOutcome } from './operationOutcome';
import { waitForOperation } from './operations';
import { Resource } from './resource.svelte';

type Translate = (key: string, params?: Record<string, string | number>) => string;

export interface JobRun {
  id: string;
  name: string;
  runningOperationId: string | null;
  unsaved: boolean;
}

export type BackupNotice =
  | { kind: 'blocked'; blockers: Blocker[]; job?: JobRun }
  | { kind: 'confirm'; reasons: Unusual[]; job?: JobRun }
  | { kind: 'error'; error: ErrorText; job?: JobRun };

export type ActionPlace = 'toolbar' | 'tab';

export class SourcePageState {
  readonly id: string;
  readonly source = new Resource<Source>();
  readonly protection = new Resource<SourceProtection>();
  readonly checks = new Resource<SourceChecks>();
  readonly latest = new Resource<Page<BackupGroup>>();
  notice = $state<BackupNotice | null>(null);
  starting = $state(false);
  startedOperationId = $state<string | null>(null);
  startedJob = $state<JobRun | null>(null);
  startedFrom = $state<ActionPlace>('toolbar');
  checking = $state(false);
  checkFrom = $state<ActionPlace>('tab');
  checkOf = $state<OutcomeOf | null>(null);
  acknowledging = $state<string | null>(null);
  acknowledged = $state<{ key: string; outcomeOf: OutcomeOf } | null>(null);
  #data: ShellData;
  #t: Translate;

  constructor(id: string, data: ShellData, t: Translate) {
    this.id = id;
    this.#data = data;
    this.#t = t;
  }

  get path(): string {
    return `/sources/${encodeURIComponent(this.id)}`;
  }

  async loadSource(): Promise<void> {
    await this.source.load(async () => (await api.get<Source>(this.path)).data);
  }

  async loadProtection(): Promise<void> {
    await this.protection.load(async () => (await api.get<SourceProtection>(`${this.path}/protection`)).data);
  }

  async loadChecks(): Promise<void> {
    await this.checks.load(async () => (await api.get<SourceChecks>(`${this.path}/checks`)).data);
  }

  async loadLatest(): Promise<void> {
    await this.latest.load(async () => (await api.page<BackupGroup>(`${this.path}/backups`, { limit: 1 })).data);
  }

  async refresh(): Promise<void> {
    await Promise.all([this.loadSource(), this.loadProtection(), this.loadChecks(), this.loadLatest()]);
  }

  running(operations: readonly Operation[] | null | undefined): Operation | null {
    return operations?.find((operation) => operation.kind === 'backup' && operation.sourceId === this.id && operation.state === 'running') ?? null;
  }

  async backUpNow(confirmed: readonly Unusual[] = [], job?: JobRun): Promise<void> {
    this.notice = null;
    await this.loadProtection();
    const protection = this.protection.data;
    const blockers = backupBlockers(protection);
    if (blockers.length > 0) {
      this.notice = job === undefined ? { kind: 'blocked', blockers } : { kind: 'blocked', blockers, job };
      return;
    }
    const reasons = job === undefined ? unusual(protection) : jobUnusual(protection, job);
    if (reasons.some((reason) => !confirmed.includes(reason))) {
      this.notice = job === undefined ? { kind: 'confirm', reasons } : { kind: 'confirm', reasons, job };
      return;
    }
    this.starting = true;
    try {
      const runningId = job === undefined ? (protection?.runningOperationId ?? null) : job.runningOperationId;
      if (runningId !== null && (confirmed.includes('running') || confirmed.includes('jobRunning'))) {
        await api.post(`/operations/${encodeURIComponent(runningId)}/cancel`);
        await waitForOperation(runningId);
      }
      const operation =
        job === undefined
          ? (await api.post<Operation>(`${this.path}/runs`, {})).data
          : (await api.post<Operation>(`${this.path}/jobs/${encodeURIComponent(job.id)}/runs`, {})).data;
      this.startedOperationId = operation.id;
      this.startedJob = job ?? null;
      await Promise.all([this.#data.loadOperations(), this.loadProtection()]);
    } catch (error) {
      const text = describeError(error, this.#t);
      this.notice = job === undefined ? { kind: 'error', error: text } : { kind: 'error', error: text, job };
    } finally {
      this.starting = false;
    }
  }

  async runChecks(from: ActionPlace): Promise<void> {
    const t = this.#t;
    this.checking = true;
    this.checkFrom = from;
    this.acknowledged = null;
    this.checkOf = runningOf(() => t('checks.runningTitle'), () => t('checks.runningText'));
    try {
      const operation = (await api.post<Operation>(`${this.path}/preflight`)).data;
      void this.#data.loadOperations();
      const finished = await waitForOperation(operation.id);
      void this.#data.loadOperations();
      this.checkOf = () => checksOutcome(finished, t);
    } catch (error) {
      this.checkOf = errorOutcome(() => t('checks.notFinishedTitle'), error, t);
    } finally {
      this.checking = false;
      await Promise.all([this.loadChecks(), this.loadProtection()]);
    }
  }

  async acknowledge(kind: string, finding: string, name: string): Promise<void> {
    const t = this.#t;
    const key = `${kind}|${finding}`;
    this.acknowledging = key;
    this.acknowledged = null;
    try {
      const result = (await api.post<SourceChecks>(`${this.path}/checks/acknowledgements`, { kind, finding })).data;
      this.checks.data = result;
      this.acknowledged = { key, outcomeOf: doneOf(() => t('checks.acknowledgedTitle'), () => t('checks.acknowledgedText', { check: name })) };
      await this.loadProtection();
    } catch (error) {
      this.acknowledged = { key, outcomeOf: errorOutcome(() => t('checks.notAcknowledged'), error, t) };
    } finally {
      this.acknowledging = null;
    }
  }
}
