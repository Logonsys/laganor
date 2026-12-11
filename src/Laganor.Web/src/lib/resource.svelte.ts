export type ResourceStatus = 'idle' | 'loading' | 'ready' | 'error';

export class Resource<T> {
  status = $state<ResourceStatus>('idle');
  data = $state<T | null>(null);
  error = $state<unknown>(null);
  #generation = 0;

  async load(fetcher: () => Promise<T>): Promise<void> {
    const generation = ++this.#generation;
    if (this.data === null) {
      this.status = 'loading';
    }
    try {
      const value = await fetcher();
      if (generation === this.#generation) {
        this.data = value;
        this.error = null;
        this.status = 'ready';
      }
    } catch (error) {
      if (generation === this.#generation) {
        this.error = error;
        if (this.data === null) {
          this.status = 'error';
        }
      }
    }
  }

  reset(): void {
    this.#generation++;
    this.status = 'idle';
    this.data = null;
    this.error = null;
  }
}
