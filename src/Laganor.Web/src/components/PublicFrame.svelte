<script lang="ts">
  import type { Snippet } from 'svelte';
  import { setup } from '../lib/app.svelte';
  import { t } from '../lib/i18n.svelte';
  import Clock from './Clock.svelte';
  import Mark from './Mark.svelte';
  import Preferences from './Preferences.svelte';

  interface Props {
    brandHref: string;
    statusText?: string;
    wide?: boolean;
    children: Snippet;
  }

  let { brandHref, statusText, wide = false, children }: Props = $props();

  const hostName = $derived(setup.status?.hostName ?? '');
</script>

<div class="app">
  <a class="skip" href="#main">{t('shell.skip')}</a>
  <div class="cardframe">
    <header class="cardbrand">
      <Mark href={brandHref} large />
      {#if hostName !== ''}<span class="mono host">{hostName}</span>{/if}
    </header>
    <main class={['card', { 'wide-card': wide }]} id="main" tabindex="-1">
      {@render children()}
    </main>
  </div>
  <footer class="sbar mono">
    {#if statusText}<span>{statusText}</span>{/if}
    <span class="grow"></span>
    <Clock />
    <Preferences />
  </footer>
</div>
