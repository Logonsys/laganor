import { api } from './app.svelte';
import { versionFromETag } from './api/client';
import type { ApiToken, RoleCapability, SecuritySettings, Session, SsoSettings, User } from './api/types';
import { Resource } from './resource.svelte';
import { isActiveToken } from './users';

export class UsersPageState {
  readonly users = new Resource<User[]>();
  readonly sessions = new Resource<Session[]>();
  readonly tokens = new Resource<ApiToken[]>();
  readonly roles = new Resource<RoleCapability[]>();
  readonly security = new Resource<{ value: SecuritySettings; version: number }>();
  readonly sso = new Resource<SsoSettings>();
  selectedUserId = $state<string | null>(null);
  addingUser = $state(false);
  creatingToken = $state(false);
  now = $state(new Date());

  selectedUser = $derived(this.users.data?.find((user) => user.id === this.selectedUserId) ?? null);
  activeTokens = $derived((this.tokens.data ?? []).filter((token) => isActiveToken(token, this.now)));
  requireSecondFactor = $derived(this.security.data?.value.requireSecondFactor ?? false);

  async load(): Promise<void> {
    await Promise.all([this.refresh(), this.roles.load(async () => (await api.get<RoleCapability[]>('/administration/roles')).data), this.loadSecurity(), this.loadSso()]);
  }

  async refresh(): Promise<void> {
    this.now = new Date();
    await Promise.all([this.loadUsers(), this.loadSessions(), this.loadTokens()]);
  }

  async loadUsers(): Promise<void> {
    await this.users.load(async () => (await api.page<User>('/users', { limit: 500 })).data.items);
  }

  async loadSessions(): Promise<void> {
    await this.sessions.load(async () => (await api.get<Session[]>('/administration/sessions')).data);
  }

  async loadTokens(): Promise<void> {
    await this.tokens.load(async () => (await api.get<ApiToken[]>('/administration/tokens')).data);
  }

  async loadSso(): Promise<void> {
    await this.sso.load(async () => (await api.get<SsoSettings>('/settings/sso')).data);
  }

  async loadSecurity(): Promise<void> {
    await this.security.load(async () => {
      const response = await api.get<SecuritySettings>('/settings/security');
      return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
    });
  }
}
