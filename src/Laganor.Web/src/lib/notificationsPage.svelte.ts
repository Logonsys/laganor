import { versionFromETag } from './api/client';
import { api } from './app.svelte';
import type { Heartbeat, HeartbeatSettings, MailServer, MailServerSettings, NotificationDelivery, NotificationOptions, Page } from './api/types';
import { Resource } from './resource.svelte';

export const deliveryPageSize = 50;

export class NotificationsPageState {
  readonly options = new Resource<NotificationOptions>();
  readonly deliveries = new Resource<Page<NotificationDelivery>>();
  readonly heartbeat = new Resource<Heartbeat>();
  readonly heartbeatSettings = new Resource<{ value: HeartbeatSettings; version: number }>();
  readonly mailServer = new Resource<MailServer>();
  readonly mailServerSettings = new Resource<{ value: MailServerSettings; version: number }>();
  adding = $state(false);
  editingId = $state<string | null>(null);

  async load(): Promise<void> {
    await Promise.all([this.loadOptions(), this.loadDeliveries(), this.loadHeartbeat(), this.loadMailServer()]);
  }

  async loadOptions(): Promise<void> {
    await this.options.load(async () => (await api.get<NotificationOptions>('/notification-options')).data);
  }

  async loadMailServer(): Promise<void> {
    await Promise.all([
      this.mailServer.load(async () => (await api.get<MailServer>('/system/mail-server')).data),
      this.mailServerSettings.load(async () => {
        const response = await api.get<MailServerSettings>('/settings/mailServer');
        return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
      })
    ]);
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
