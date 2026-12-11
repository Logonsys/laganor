export const intervals = {
  operations: 10_000,
  inventory: 30_000,
  audit: 30_000
} as const;

export interface Poller {
  refresh(): void;
  stop(): void;
}

export function startPolling(task: () => Promise<unknown>, intervalMs: number, doc: Document = document): Poller {
  let timer: ReturnType<typeof setTimeout> | null = null;
  let stopped = false;
  let running = false;
  let again = false;

  const clear = (): void => {
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
  };

  const schedule = (): void => {
    clear();
    if (!stopped && doc.visibilityState !== 'hidden') {
      timer = setTimeout(() => void tick(), intervalMs);
    }
  };

  const tick = async (): Promise<void> => {
    timer = null;
    if (stopped) {
      return;
    }
    if (running) {
      again = true;
      return;
    }
    running = true;
    try {
      await task();
    } catch {
      timer = null;
    } finally {
      running = false;
      if (again && !stopped) {
        again = false;
        void tick();
      } else {
        schedule();
      }
    }
  };

  const onVisibility = (): void => {
    if (doc.visibilityState === 'hidden') {
      clear();
    } else if (timer === null && !running) {
      void tick();
    }
  };

  doc.addEventListener('visibilitychange', onVisibility);
  void tick();

  return {
    refresh: () => {
      clear();
      void tick();
    },
    stop: () => {
      stopped = true;
      clear();
      doc.removeEventListener('visibilitychange', onVisibility);
    }
  };
}
