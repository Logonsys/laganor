<script lang="ts">
  import { onMount } from 'svelte';
  import { formatClock } from '../lib/format';

  let now = $state(new Date());

  onMount(() => {
    const timer = setInterval(() => {
      now = new Date();
    }, 1000);
    return () => clearInterval(timer);
  });
</script>

<time datetime={now.toISOString()}>{formatClock(now)}</time>
