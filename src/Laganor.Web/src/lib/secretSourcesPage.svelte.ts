import { api } from './app.svelte';
import type { ExternalSecret, SecretSourceOptions } from './api/types';
import { Resource } from './resource.svelte';

export class SecretSourcesPageState {
  readonly options = new Resource<SecretSourceOptions>();
  readonly secrets = new Resource<ExternalSecret[]>();
  adding = $state(false);

  async load(): Promise<void> {
    await Promise.all([this.loadOptions(), this.loadSecrets()]);
  }

  async loadOptions(): Promise<void> {
    await this.options.load(async () => (await api.get<SecretSourceOptions>('/secret-source-options')).data);
  }

  async loadSecrets(): Promise<void> {
    await this.secrets.load(async () => (await api.get<ExternalSecret[]>('/external-secrets')).data);
  }

  async refreshAll(): Promise<ExternalSecret[]> {
    const fresh = (await api.post<ExternalSecret[]>('/external-secrets/refresh')).data;
    await this.secrets.load(() => Promise.resolve(fresh));
    return fresh;
  }
}
