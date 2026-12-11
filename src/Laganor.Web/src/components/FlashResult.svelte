<script lang="ts">
  import { untrack } from 'svelte';
  import ActionResult from './ActionResult.svelte';
  import type { OutcomeOf } from '../lib/actionResult';
  import { flash } from '../lib/flash.svelte';
  import { router } from '../lib/router.svelte';

  let shownOf = $state<OutcomeOf | null>(null);
  let shownAt = '';
  const outcome = $derived(shownOf === null ? null : shownOf());

  $effect(() => {
    const here = router.current();
    const pending = flash.pending;
    untrack(() => {
      if (pending !== null && pending.path === here) {
        shownOf = pending.outcomeOf;
        shownAt = here;
        flash.pending = null;
      } else if (here !== shownAt) {
        shownOf = null;
      }
    });
  });
</script>

{#if outcome !== null}
  <div class="flash-result"><ActionResult {outcome} tasks={false} /></div>
{/if}
