<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import ActionResult from './ActionResult.svelte';
  import type { ActionOutcome } from '../lib/actionResult';
  import type { Operation } from '../lib/api/types';
  import { i18n } from '../lib/i18n.svelte';

  interface Props {
    operation: Operation;
    describe: (operation: Operation) => ActionOutcome;
    finished?: Snippet;
  }

  let { operation, describe, finished }: Props = $props();

  const key = $derived(`${operation.id}:${operation.state}:${i18n.language}:${operation.errorMessage ?? ''}`);
  const outcome = $derived.by(() => {
    void key;
    return untrack(() => describe(operation));
  });
</script>

<ActionResult {outcome} />
{#if operation.state !== 'running' && finished !== undefined}{@render finished()}{/if}
