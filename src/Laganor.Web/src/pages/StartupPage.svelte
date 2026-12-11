<script lang="ts">
  import PublicFrame from '../components/PublicFrame.svelte';
  import { t } from '../lib/i18n.svelte';
  import { describeError } from '../lib/errors';

  interface Props {
    error: unknown;
    onretry: () => void;
  }

  let { error, onretry }: Props = $props();

  const failure = $derived(error === null ? null : describeError(error, t));
</script>

<svelte:head>
  <title>Laganor</title>
</svelte:head>

<PublicFrame brandHref="/">
  <section class="box" aria-label={t('startup.title')}>
    <h1>{t('startup.title')}</h1>
    {#if failure === null}
      <p class="msg" role="status">{t('state.loading')}</p>
    {:else}
      <p class="msg err" role="alert">{failure.title}{#if failure.code}<span class="code mono">{failure.code}</span>{/if}</p>
      <div class="status-panel"><div class="tb"><button type="button" onclick={onretry}>{t('startup.retry')}</button></div></div>
    {/if}
  </section>
</PublicFrame>
