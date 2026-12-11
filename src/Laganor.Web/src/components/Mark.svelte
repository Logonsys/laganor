<script lang="ts">
  import { t } from '../lib/i18n.svelte';

  interface Props {
    href: string;
  }

  let { href }: Props = $props();
</script>

<a class="brand" {href}><span class="mark" role="img" aria-label={t('topbar.mark')}></span>Laganor</a>
