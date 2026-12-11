import { versionFromETag } from './api/client';
import { api } from './app.svelte';
import type { Heartbeat, HeartbeatSettings, NotificationDelivery, NotificationOptions, Page } from './api/types';
import { Resource } from './resource.svelte';

export const deliveryPageSize = 50;

export class NotificationsPageState {
  readonly options = new Resource<NotificationOptions>();
  readonly deliveries = new Resource<Page<NotificationDelivery>>();
  readonly heartbeat = new Resource<Heartbeat>();
  readonly heartbeatSettings = new Resource<{ value: HeartbeatSettings; version: number }>();
  adding = $state(false);
  editingId = $state<string | null>(null);

  async load(): Promise<void> {
    await Promise.all([this.options.load(async () => (await api.get<NotificationOptions>('/notification-options')).data), this.loadDeliveries(), this.loadHeartbeat()]);
  }

  async loadHeartbeat(): Promise<void> {
    await Promise.all([this.loadHeartbeatStatus(), this.loadHeartbeatSettings()]);
  }

  async loadHeartbeatStatus(): Promise<void> {
    await this.heartbeat.load(async () => (await api.get<Heartbeat>('/system/heartbeat')).data);
  }

  async loadHeartbeatSettings(): Promise<void> {
    await this.heartbeatSettings.load(async () => {
      const response = await api.get<HeartbeatSettings>('/settings/heartbeat');
      return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
    });
  }

  async loadDeliveries(): Promise<void> {
    await this.deliveries.load(async () => (await api.page<NotificationDelivery>('/notification-deliveries', { limit: deliveryPageSize })).data);
  }
}
