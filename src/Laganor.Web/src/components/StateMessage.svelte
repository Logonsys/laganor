<script lang="ts">
  import { t } from '../lib/i18n.svelte';
  import { describeError } from '../lib/errors';
  import type { ResourceStatus } from '../lib/resource.svelte';

  interface Props {
    status: ResourceStatus;
    error: unknown;
  }

  let { status, error }: Props = $props();

  const failure = $derived(status === 'error' ? describeError(error, t) : null);
</script>

{#if failure !== null}
  <p class="msg err" role="alert">{failure.title}{#if failure.code}<span class="code mono">{failure.code}</span>{/if}</p>
{:else}
  <p class="msg" role="status">{t('state.loading')}</p>
{/if}
