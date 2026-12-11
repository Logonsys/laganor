import { createClient } from './api/client';
import type { Me, Role, SetupStatus, SignInResponse } from './api/types';
import { i18n, isLanguage, type Language } from './i18n.svelte';
import { isPublic, paths, router, signInHref } from './router.svelte';

class Connection {
  connected = $state(true);

  set(connected: boolean): void {
    if (this.connected !== connected) {
      this.connected = connected;
    }
  }
}

class Session {
  me = $state<Me | null>(null);
  role = $derived<Role | null>(this.me?.effectiveRole ?? null);
  #csrf: string | null = null;

  get csrfToken(): string | null {
    return this.#csrf;
  }

  signedIn(me: Me): void {
    this.me = me;
    if (me.csrfToken !== null && me.csrfToken !== undefined) {
      this.#csrf = me.csrfToken;
    }
  }

  acceptSignIn(response: SignInResponse): void {
    this.#csrf = response.csrfToken;
  }

  clear(): void {
    this.me = null;
    this.#csrf = null;
  }
}

class SetupState {
  status = $state<SetupStatus | null>(null);

  set(status: SetupStatus): void {
    this.status = status;
  }

  markFinished(): void {
    if (this.status !== null) {
      this.status = { ...this.status, setupRequired: false, setupFinished: true };
    }
  }

  get finished(): boolean {
    return this.status?.setupFinished ?? false;
  }
}

export const connection = new Connection();
export const session = new Session();
export const setup = new SetupState();

export const unsavedLanguageKey = 'laganor.language.unsaved';

function browserStorage(): Storage | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

function markUnsaved(language: Language | null): void {
  try {
    if (language === null) {
      browserStorage()?.removeItem(unsavedLanguageKey);
    } else {
      browserStorage()?.setItem(unsavedLanguageKey, language);
    }
  } catch {
    return;
  }
}

function unsavedLanguage(): string | null {
  try {
    return browserStorage()?.getItem(unsavedLanguageKey) ?? null;
  } catch {
    return null;
  }
}

export function applyUserLanguage(me: Me): void {
  const language = me.user.language;
  if (unsavedLanguage() === i18n.language) {
    if (language === i18n.language) {
      markUnsaved(null);
    } else {
      void chooseLanguage(i18n.language);
    }
    return;
  }
  if (isLanguage(language) && language !== i18n.language) {
    i18n.setLanguage(language);
  }
}

let wantedLanguage: Language | null = null;
let savingLanguage = false;

export async function chooseLanguage(language: Language): Promise<void> {
  i18n.setLanguage(language);
  markUnsaved(language);
  wantedLanguage = language;
  if (savingLanguage) {
    return;
  }
  savingLanguage = true;
  try {
    while (session.me !== null && session.me.authenticationMethod === 'session' && wantedLanguage !== null && session.me.user.language !== wantedLanguage) {
      const updated = (await api.put<Me['user']>('/auth/me/language', { language: wantedLanguage })).data;
      if (session.me !== null) {
        session.me = { ...session.me, user: updated };
      }
    }
  } catch {
    wantedLanguage = null;
  } finally {
    savingLanguage = false;
    if (session.me !== null && session.me.user.language === i18n.language) {
      markUnsaved(null);
    }
  }
}

export function handleUnauthorized(): void {
  const wasSignedIn = session.me !== null;
  session.clear();
  if (!isPublic(router.route)) {
    router.navigate(signInHref(router.current()), { replace: !wasSignedIn });
  }
}

export function handleSetupRequired(): void {
  session.clear();
  if (router.route.name !== 'setup') {
    router.navigate(paths.setup, { replace: true });
  }
}

export const api = createClient({
  csrfToken: () => session.csrfToken,
  language: () => i18n.language,
  onUnauthorized: handleUnauthorized,
  onSetupRequired: handleSetupRequired,
  onConnectionChange: (connected) => connection.set(connected)
});
