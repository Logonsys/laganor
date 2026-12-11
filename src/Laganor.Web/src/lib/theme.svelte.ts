export type Theme = 'dark' | 'light';

export const themes: readonly Theme[] = ['dark', 'light'];
export const themeStorageKey = 'laganor.theme';
export const defaultTheme: Theme = 'dark';

export function isTheme(value: unknown): value is Theme {
  return value === 'dark' || value === 'light';
}

export function readStoredTheme(storage: Pick<Storage, 'getItem'> | null): Theme {
  try {
    const value = storage?.getItem(themeStorageKey);
    return isTheme(value) ? value : defaultTheme;
  } catch {
    return defaultTheme;
  }
}

function safeStorage(): Storage | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

class ThemeStore {
  theme = $state<Theme>(readStoredTheme(safeStorage()));

  constructor() {
    this.apply();
  }

  setTheme(theme: Theme): void {
    this.theme = theme;
    this.apply();
    try {
      safeStorage()?.setItem(themeStorageKey, theme);
    } catch {
      return;
    }
  }

  private apply(): void {
    if (typeof document !== 'undefined') {
      document.documentElement.dataset.theme = this.theme;
    }
  }
}

export const theme = new ThemeStore();
