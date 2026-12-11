import { api, session, setup } from './app.svelte';
import type { Key, SetupProgress, SetupStatus, SystemInfo } from './api/types';
import { currentStep, wizardSteps, type StepView } from './setup';

export type TokenState = 'pending' | 'checking' | 'accepted' | 'rejected';

export class WizardState {
  status = $state<SetupStatus | null>(null);
  progress = $state<SetupProgress | null>(null);
  system = $state<SystemInfo | null>(null);
  keys = $state<Key[]>([]);
  tokenState = $state<TokenState>('pending');
  token = $state('');
  loadError = $state<unknown>(null);

  signedIn = $derived(session.me !== null && this.progress !== null);
  steps = $derived<StepView[]>(wizardSteps(this.progress, this.tokenState === 'accepted' || this.progress !== null));
  current = $derived(currentStep(this.steps));
  activeKey = $derived(this.keys.find((key) => key.state === 'active') ?? null);

  stepState(number: number): StepView['state'] {
    return this.steps.find((step) => step.number === number)?.state ?? 'not-started';
  }

  async loadStatus(): Promise<void> {
    const status = (await api.get<SetupStatus>('/setup')).data;
    this.status = status;
    setup.set(status);
  }

  async refresh(): Promise<void> {
    if (session.me === null) {
      return;
    }
    const [progress, system, keys] = await Promise.all([
      api.get<SetupProgress>('/setup/progress'),
      api.get<SystemInfo>('/system/info'),
      api.get<Key[]>('/keys')
    ]);
    this.progress = progress.data;
    this.system = system.data;
    this.keys = keys.data;
  }

  clearToken(): void {
    this.token = '';
  }
}
