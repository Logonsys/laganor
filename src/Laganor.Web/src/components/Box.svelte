<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { ResourceStatus } from '../lib/resource.svelte';
  import StateMessage from './StateMessage.svelte';

  interface Props {
    title: string;
    aside?: string;
    status?: ResourceStatus;
    error?: unknown;
    empty?: boolean;
    emptyText?: string;
    wide?: boolean;
    id?: string;
    children?: Snippet;
  }

  let { title, aside, status = 'ready', error = null, empty = false, emptyText = '', wide = false, id, children }: Props = $props();
</script>

<section class={['box', { wide }]} {id} aria-label={title}>
  <h2>{title}{#if aside}<span>{aside}</span>{/if}</h2>
  {#if status !== 'ready'}
    <StateMessage {status} {error} />
  {:else if empty}
    <p class="msg">{emptyText}</p>
  {:else if children}
    {@render children()}
  {/if}
</section>
