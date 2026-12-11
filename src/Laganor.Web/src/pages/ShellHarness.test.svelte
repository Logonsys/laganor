<script lang="ts">
  import { untrack, type Component } from 'svelte';
  import { provideShell } from '../lib/context';
  import type { ShellData } from '../lib/data.svelte';

  interface Props {
    data: ShellData;
    page: Component<{ editId: string | null }>;
    editId?: string | null;
  }

  let { data, page: Page, editId = null }: Props = $props();
  provideShell(untrack(() => data));
</script>

<Page {editId} />