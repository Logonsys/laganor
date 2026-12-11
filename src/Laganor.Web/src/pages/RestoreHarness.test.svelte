<script lang="ts">
  import { untrack, type Component } from 'svelte';
  import { provideShell } from '../lib/context';
  import type { ShellData } from '../lib/data.svelte';

  interface Props {
    data: ShellData;
    page: Component<{ id: string; database: string | null; backup: string | null }>;
    id: string;
  }

  let { data, page: Page, id }: Props = $props();
  provideShell(untrack(() => data));
</script>

<Page {id} database={null} backup={null} />
