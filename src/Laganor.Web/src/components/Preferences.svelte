<script lang="ts">
  import { chooseLanguage } from '../lib/app.svelte';
  import { i18n, t, type Language } from '../lib/i18n.svelte';
  import { theme, type Theme } from '../lib/theme.svelte';
  import Segmented from './Segmented.svelte';

  const languageOptions = $derived<{ value: Language; label: string; lang: string }[]>([
    { value: 'en', label: t('language.en'), lang: 'en' },
    { value: 'tr', label: t('language.tr'), lang: 'tr' }
  ]);

  const themeOptions = $derived<{ value: Theme; label: string }[]>([
    { value: 'dark', label: t('theme.dark') },
    { value: 'light', label: t('theme.light') }
  ]);
</script>

<Segmented name="language" label={t('status.language')} options={languageOptions} value={i18n.language} compact onchange={(value) => void chooseLanguage(value)} />
<Segmented name="theme" label={t('status.theme')} options={themeOptions} value={theme.theme} compact onchange={(value) => theme.setTheme(value)} />
