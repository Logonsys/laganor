import { api } from './app.svelte';
import { versionFromETag } from './api/client';
import type { AuditRecord, EncryptionSettings, KeySummary, Machine, Page, User } from './api/types';
import { doneOf, runningOf, type OutcomeOf } from './actionResult';
import { errorOutcome } from './errors';
import { t } from './i18n.svelte';
import { selectedKey } from './keys';
import { Resource } from './resource.svelte';

export type SettingsBox = 'escrow' | 'rotation';

export type KeysPanel = 'export' | 'import' | 'rotate' | 'delete' | null;

export const eventPageSize = 10;

export class KeysPageState {
  readonly summary = new Resource<KeySummary>();
  readonly settings = new Resource<{ value: EncryptionSettings; version: number }>();
  readonly machine = new Resource<Machine>();
  readonly users = new Resource<User[]>();
  readonly events = new Resource<Page<AuditRecord>>();
  requested = $state<string | null>(null);
  panel = $state<KeysPanel>(null);
  eventOffset = $state(0);
  saving = $state(false);
  settingsResult = $state<{ box: SettingsBox; outcomeOf: OutcomeOf } | null>(null);
  focusConfirm = $state(0);

  selected = $derived(this.summary.data === null ? null : selectedKey(this.summary.data.keys, this.requested));
  active = $derived(this.summary.data?.keys.find((key) => key.state === 'active') ?? null);

  async load(): Promise<void> {
    await Promise.all([
      this.refresh(),
      this.settings.load(async () => {
        const response = await api.get<EncryptionSettings>('/settings/encryption');
        return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
      }),
      this.machine.load(async () => (await api.get<Machine>('/system/machine')).data),
      this.users.load(async () => (await api.page<User>('/users', { limit: 500 })).data.items),
      this.loadEvents()
    ]);
  }

  async refresh(): Promise<void> {
    await this.summary.load(async () => (await api.get<KeySummary>('/keys/summary')).data);
  }

  async loadEvents(offset = this.eventOffset): Promise<void> {
    this.eventOffset = offset;
    await this.events.load(async () => (await api.page<AuditRecord>('/audit', { offset, limit: eventPageSize }, { targetType: 'encryption-key' })).data);
  }

  async afterChange(): Promise<void> {
    await Promise.all([this.refresh(), this.loadEvents(0)]);
  }

  async saveSettings(change: Partial<EncryptionSettings>, box: SettingsBox, message: () => string): Promise<boolean> {
    const current = this.settings.data;
    if (current === null || this.saving) {
      return false;
    }
    this.saving = true;
    this.settingsResult = { box, outcomeOf: runningOf(() => t('busy.saving')) };
    try {
      const response = await api.put<EncryptionSettings>('/settings/encryption', { ...current.value, ...change }, { ifMatch: current.version });
      this.settings.data = { value: response.data, version: versionFromETag(response.etag) ?? current.version + 1 };
      this.settingsResult = { box, outcomeOf: doneOf(() => t('result.saved'), message) };
      await Promise.all([this.refresh(), this.loadEvents(0)]);
      return true;
    } catch (error) {
      this.settingsResult = { box, outcomeOf: errorOutcome(() => t('result.notSaved'), error, t) };
      await this.settings.load(async () => {
        const response = await api.get<EncryptionSettings>('/settings/encryption');
        return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
      });
      return false;
    } finally {
      this.saving = false;
    }
  }
}
