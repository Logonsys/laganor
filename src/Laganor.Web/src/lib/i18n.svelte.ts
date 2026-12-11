import en from '../i18n/en.json';
import tr from '../i18n/tr.json';

export type Language = 'en' | 'tr';
export type Messages = Record<string, string>;
export type Params = Record<string, string | number>;

export const languages: readonly Language[] = ['en', 'tr'];
export const languageStorageKey = 'laganor.language';
export const catalogs: Record<Language, Messages> = { en, tr };

export function isLanguage(value: unknown): value is Language {
  return value === 'en' || value === 'tr';
}

export function languageFromBrowser(preferences: readonly string[]): Language {
  const first = preferences.find((value) => value.trim() !== '');
  return first !== undefined && first.trim().toLowerCase().startsWith('tr') ? 'tr' : 'en';
}

export function readStoredLanguage(storage: Pick<Storage, 'getItem'> | null): Language | null {
  try {
    const value = storage?.getItem(languageStorageKey);
    return isLanguage(value) ? value : null;
  } catch {
    return null;
  }
}

export function initialLanguage(storage: Pick<Storage, 'getItem'> | null, preferences: readonly string[]): Language {
  return readStoredLanguage(storage) ?? languageFromBrowser(preferences);
}

export function translate(messages: Messages, fallback: Messages, key: string, params?: Params): string {
  const template = messages[key] ?? fallback[key] ?? key;
  if (params === undefined) {
    return template;
  }
  return template.replace(/\{(\w+)\}/g, (whole, name: string) => (name in params ? String(params[name]) : whole));
}

function safeStorage(): Storage | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

function browserPreferences(): readonly string[] {
  if (typeof navigator === 'undefined') {
    return [];
  }
  return navigator.languages.length > 0 ? navigator.languages : [navigator.language];
}

class I18n {
  language = $state<Language>(initialLanguage(safeStorage(), browserPreferences()));

  constructor() {
    this.apply();
  }

  t = (key: string, params?: Params): string => translate(catalogs[this.language], catalogs.en, key, params);

  has = (key: string): boolean => key in catalogs[this.language];

  plural = (key: string, count: number, params: Params = {}): string => {
    const form = new Intl.PluralRules(this.language).select(count) === 'one' ? 'one' : 'other';
    return this.t(`${key}.${form}`, { count: this.number(count), ...params });
  };

  number = (value: number, fractionDigits = 0): string =>
    new Intl.NumberFormat(this.language, { maximumFractionDigits: fractionDigits, minimumFractionDigits: 0 }).format(value);

  setLanguage(language: Language): void {
    this.language = language;
    this.apply();
    try {
      safeStorage()?.setItem(languageStorageKey, language);
    } catch {
      return;
    }
  }

  private apply(): void {
    if (typeof document !== 'undefined') {
      document.documentElement.lang = this.language;
    }
  }
}

export const i18n = new I18n();
export const t = (key: string, params?: Params): string => i18n.t(key, params);
