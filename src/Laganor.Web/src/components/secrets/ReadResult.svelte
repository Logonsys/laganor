<script lang="ts">
  import type { SecretProbe } from '../../lib/api/types';
  import { i18n, t } from '../../lib/i18n.svelte';

  interface Props {
    probe: SecretProbe | null;
    failure: string | null;
    reading: boolean;
    hint: string;
  }

  let { probe, failure, reading, hint }: Props = $props();

  const detail = $derived(
    probe === null || !probe.found
      ? ''
      : probe.version == null
        ? i18n.plural('secretSources.probe.found', probe.length)
        : i18n.plural('secretSources.probe.foundVersion', probe.length, { version: probe.version })
  );
</script>

{#if reading}
  <span class="read-result" role="status">{t('secretSources.probe.reading')}</span>
{:else if failure !== null}
  <span class="read-result failed" role="alert"><strong>{t('secretSources.probe.notRead')}</strong> {failure}</span>
{:else if probe !== null && probe.found}
  <span class="read-result" role="status"><strong>{t('secretSources.probe.done')}</strong> {detail}</span>
{:else if probe !== null}
  <span class="read-result failed" role="alert">
    <strong>{t('secretSources.probe.notRead')}</strong> {probe.errorMessage ?? probe.errorCode}
    {#if probe.errorFix != null}<span class="fix">{probe.errorFix}</span>{/if}
  </span>
{:else}
  <span class="hint">{hint}</span>
{/if}
