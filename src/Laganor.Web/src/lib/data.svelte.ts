import { api } from './app.svelte';
import type { AuditRecord, Engine, Key, NotificationChannel, Operation, Overview, OverviewStatistics, Page, Role, SecretSource, Source, StorageKind, StorageTarget, SystemInfo, User } from './api/types';
import { canReadAudit, canReadKeys } from './permissions';
import { intervals, startPolling, type Poller } from './polling';
import { ProgressTracker } from './progress.svelte';
import { Resource } from './resource.svelte';

export const recentTaskLimit = 25;
export const recentEventLimit = 50;

async function get<T>(path: string): Promise<T> {
  return (await api.get<T>(path)).data;
}

export class ShellData {
  readonly system = new Resource<SystemInfo>();
  readonly engines = new Resource<Engine[]>();
  readonly sources = new Resource<Source[]>();
  readonly targets = new Resource<StorageTarget[]>();
  readonly storageKinds = new Resource<StorageKind[]>();
  readonly keys = new Resource<Key[]>();
  readonly userCount = new Resource<number>();
  readonly notificationChannels = new Resource<NotificationChannel[]>();
  readonly secretSources = new Resource<SecretSource[]>();
  readonly overview = new Resource<Overview>();
  readonly statistics = new Resource<OverviewStatistics>();
  readonly operations = new Resource<Page<Operation>>();
  readonly failedOperations = new Resource<number>();
  readonly audit = new Resource<Page<AuditRecord>>();
  readonly progress = new ProgressTracker(() => {
    this.#operationsPoller?.refresh();
    void this.refreshOverview();
  });

  #role: Role;
  #inventoryPoller: Poller | null = null;
  #operationsPoller: Poller | null = null;
  #auditPoller: Poller | null = null;

  constructor(role: Role) {
    this.#role = role;
  }

  start(): void {
    this.#inventoryPoller = startPolling(() => this.loadInventory(), intervals.inventory);
    this.#operationsPoller = startPolling(() => this.loadOperations(), intervals.operations);
  }

  stop(): void {
    this.#inventoryPoller?.stop();
    this.#operationsPoller?.stop();
    this.#auditPoller?.stop();
    this.#auditPoller = null;
    this.progress.stop();
  }

  refreshStatistics(): Promise<void> {
    return this.statistics.load(() => get<OverviewStatistics>('/overview/statistics'));
  }

  refreshOverview(): Promise<void> {
    return this.overview.load(() => get<Overview>('/overview'));
  }

  async refreshLocalized(): Promise<void> {
    await Promise.all([
      this.refreshOverview(),
      this.engines.load(() => get<Engine[]>('/engines')),
      this.storageKinds.load(() => get<StorageKind[]>('/storage-kinds')),
      this.loadOperations(),
      this.refreshNotifications()
    ]);
  }

  watchAudit(active: boolean): void {
    if (active && this.#auditPoller === null && canReadAudit(this.#role)) {
      this.#auditPoller = startPolling(() => this.loadAudit(), intervals.audit);
    } else if (!active && this.#auditPoller !== null) {
      this.#auditPoller.stop();
      this.#auditPoller = null;
    }
  }

  async loadInventory(): Promise<void> {
    const tasks: Promise<void>[] = [
      this.system.load(() => get<SystemInfo>('/system/info')),
      this.engines.load(() => get<Engine[]>('/engines')),
      this.sources.load(() => get<Source[]>('/sources')),
      this.targets.load(() => get<StorageTarget[]>('/storage-targets')),
      this.storageKinds.load(() => get<StorageKind[]>('/storage-kinds')),
      this.refreshNotifications(),
      this.refreshSecretSources(),
      this.refreshOverview()
    ];
    if (canReadKeys(this.#role)) {
      tasks.push(this.keys.load(() => get<Key[]>('/keys')));
      tasks.push(this.userCount.load(async () => (await api.page<User>('/users', { limit: 1 })).data.total));
    }
    await Promise.all(tasks);
  }

  async loadOperations(): Promise<void> {
    await Promise.all([
      this.operations.load(async () => (await api.page<Operation>('/operations', { limit: recentTaskLimit })).data),
      this.failedOperations.load(async () => (await api.page<Operation>('/operations', { limit: 1 }, { state: 'failed' })).data.total)
    ]);
    this.progress.track(this.operations.data?.items ?? []);
  }

  async refreshKeys(): Promise<void> {
    await Promise.all([this.keys.load(() => get<Key[]>('/keys')), this.refreshOverview()]);
  }

  refreshNotifications(): Promise<void> {
    return this.notificationChannels.load(() => get<NotificationChannel[]>('/notification-channels'));
  }

  refreshSecretSources(): Promise<void> {
    return this.secretSources.load(() => get<SecretSource[]>('/secret-sources'));
  }

  async refreshUsers(): Promise<void> {
    await this.userCount.load(async () => (await api.page<User>('/users', { limit: 1 })).data.total);
  }

  async loadAudit(): Promise<void> {
    await this.audit.load(async () => (await api.page<AuditRecord>('/audit', { limit: recentEventLimit })).data);
  }
}
