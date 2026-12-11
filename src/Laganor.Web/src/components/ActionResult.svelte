<script lang="ts">
  import { tick } from 'svelte';
  import type { ActionOutcome } from '../lib/actionResult';
  import { formatUtcTime } from '../lib/format';
  import { t } from '../lib/i18n.svelte';

  interface Props {
    outcome: ActionOutcome | null;
    tasks?: boolean;
  }

  let { outcome, tasks = true }: Props = $props();

  let element = $state<HTMLElement | null>(null);
  let shown: ActionOutcome | null = null;

  $effect(() => {
    if (outcome !== null && outcome.state !== 'running' && outcome !== shown) {
      shown = outcome;
      void tick().then(() => {
        if (document.activeElement?.getAttribute('aria-invalid') !== 'true') {
          element?.focus();
        }
      });
    }
  });
</script>

{#if outcome !== null}
  <div class="action-result" class:failed={outcome.state === 'failed'} class:running={outcome.state === 'running'} role={outcome.state === 'failed' ? 'alert' : 'status'} tabindex="-1" bind:this={element}>
    <p>
      <strong>{outcome.title}</strong>{#if outcome.text}{' '}<span>{outcome.text}</span>{/if}{#if outcome.code}<span class="code mono">{outcome.code}</span>{/if}
      {#if outcome.time}<span class="mono time">{formatUtcTime(outcome.time)}</span>{/if}
    </p>
    {#if outcome.fix}<p class="fix-line">{outcome.fix}</p>{/if}
    {#if outcome.state === 'running' && tasks}<p class="hint">{t('action.followInTasks')}</p>{/if}
  </div>
{/if}
