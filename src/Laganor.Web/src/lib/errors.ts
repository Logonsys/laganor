import { failedOf, type OutcomeOf } from './actionResult';
import { ApiError, NetworkError } from './api/client';

export interface ErrorText {
  title: string;
  code: string;
}

type Translate = (key: string, params?: Record<string, string | number>) => string;

export function describeError(error: unknown, t: Translate): ErrorText {
  if (error instanceof ApiError) {
    return {
      title: error.title !== '' ? error.title : t('error.http', { status: error.status }),
      code: error.code !== '' ? error.code : `HTTP ${error.status}`
    };
  }
  if (error instanceof NetworkError) {
    return { title: t('error.network'), code: '' };
  }
  return { title: t('error.unexpected'), code: '' };
}

export function errorOutcome(title: () => string, error: unknown, t: Translate): OutcomeOf {
  const code = describeError(error, t).code;
  return failedOf(title, () => describeError(error, t).title, null, code === '' ? null : code);
}
