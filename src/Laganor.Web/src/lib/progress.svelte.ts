import { SvelteMap } from 'svelte/reactivity';
import { apiBase } from './api/client';
import type { Operation, OperationKind } from './api/types';

export interface Progress {
  percent: number | null;
  phase: string | null;
  unit: string | null;
  index: number | null;
  total: number | null;
}

type Translate = (key: string, params?: Record<string, string | number>) => string;

function record(value: unknown): Record<string, unknown> | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : null;
}

function numberOrNull(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function stringOrNull(value: unknown): string | null {
  return typeof value === 'string' && value !== '' ? value : null;
}

const transferKinds: readonly OperationKind[] = ['restore', 'globals-restore', 'verify', 'download', 'copy'];

export function readProgress(kind: OperationKind, payload: unknown): Progress | null {
  const data = record(record(payload)?.data);
  if (data === null) {
    return null;
  }
  if (kind === 'backup') {
    const total = numberOrNull(data.total);
    const run = numberOrNull(data.runPercent);
    return {
      percent: run ?? numberOrNull(data.percent),
      phase: stringOrNull(data.phase),
      unit: stringOrNull(data.unit),
      index: total !== null && total > 0 ? numberOrNull(data.index) : null,
      total: total !== null && total > 0 ? total : null
    };
  }
  if (transferKinds.includes(kind)) {
    const completed = numberOrNull(data.completed);
    const total = numberOrNull(data.total);
    const percent = numberOrNull(data.percent);
    const steps = numberOrNull(data.steps);
    return {
      percent: percent !== null ? Math.max(0, Math.min(100, Math.floor(percent))) : completed !== null && total !== null && total > 0 ? Math.min(100, Math.floor((completed / total) * 100)) : null,
      phase: stringOrNull(data.phase),
      unit: null,
      index: steps !== null && steps > 1 ? numberOrNull(data.step) : null,
      total: steps !== null && steps > 1 ? steps : null
    };
  }
  return null;
}

export function readSnapshot(operation: Pick<Operation, 'kind' | 'progress'>): Progress | null {
  return operation.progress == null ? null : readProgress(operation.kind, { data: operation.progress });
}

export function progressText(kind: OperationKind, progress: Progress | null | undefined, t: Translate): string {
  if (progress === null || progress === undefined) {
    return t('operation.state.running');
  }
  const prefix = kind === 'backup' ? 'phase.backup.' : kind === 'copy' ? 'phase.copy.' : 'phase.restore.';
  const phase = progress.phase === null ? t('operation.state.running') : t(prefix + progress.phase);
  const subject = progress.unit === null ? phase : t('progress.unit', { phase, unit: progress.unit });
  const counted =
    progress.index !== null && progress.total !== null ? t('progress.counted', { text: subject, index: progress.index, total: progress.total }) : subject;
  return progress.percent === null ? counted : t('progress.percent', { percent: progress.percent, text: counted });
}

const maxStreams = 5;

export class ProgressTracker {
  readonly progress = new SvelteMap<string, Progress>();
  #streams = new Map<string, EventSource>();
  #onFinished: () => void;

  constructor(onFinished: () => void) {
    this.#onFinished = onFinished;
  }

  track(operations: readonly Operation[]): void {
    if (typeof EventSource === 'undefined') {
      return;
    }
    const running = operations.filter((operation) => operation.state === 'running').slice(0, maxStreams);
    const wanted = new Set(running.map((operation) => operation.id));
    for (const [id, stream] of this.#streams) {
      if (!wanted.has(id)) {
        stream.close();
        this.#streams.delete(id);
        this.progress.delete(id);
      }
    }
    for (const operation of running) {
      if (!this.progress.has(operation.id)) {
        const snapshot = readSnapshot(operation);
        if (snapshot !== null) {
          this.progress.set(operation.id, snapshot);
        }
      }
      if (!this.#streams.has(operation.id)) {
        this.#open(operation);
      }
    }
  }

  stop(): void {
    for (const stream of this.#streams.values()) {
      stream.close();
    }
    this.#streams.clear();
  }

  #open(operation: Operation): void {
    const stream = new EventSource(`${apiBase}/operations/${encodeURIComponent(operation.id)}/events`);
    this.#streams.set(operation.id, stream);
    const onProgress = (event: Event): void => {
      try {
        const value = readProgress(operation.kind, JSON.parse((event as MessageEvent<string>).data));
        if (value !== null) {
          this.progress.set(operation.id, value);
        }
      } catch {
        return;
      }
    };
    stream.addEventListener('progress', onProgress);
    stream.addEventListener('copy', onProgress);
    stream.addEventListener('completed', () => {
      stream.close();
      this.#streams.delete(operation.id);
      this.progress.delete(operation.id);
      this.#onFinished();
    });
    stream.addEventListener('error', () => {
      if (stream.readyState === EventSource.CLOSED) {
        this.#streams.delete(operation.id);
      }
    });
  }
}
