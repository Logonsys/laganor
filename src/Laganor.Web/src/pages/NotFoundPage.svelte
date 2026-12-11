<script lang="ts">
  import Box from '../components/Box.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import { useShell } from '../lib/context';
  import { t } from '../lib/i18n.svelte';
  import { hrefFor } from '../lib/router.svelte';

  interface Props {
    path: string;
  }

  let { path }: Props = $props();

  const data = useShell();
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
</script>

<PaneHeader crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('notFound.title') }]} title={t('notFound.title')} tabsLabel={t('notFound.sections')} tabHref={path} />

<div class="content">
  <Box title={t('notFound.title')}>
    <p class="msg">{t('notFound.text')} <span class="mono">{path}</span></p>
    <p class="msg"><a href={hrefFor({ name: 'host' })}>{t('notFound.back', { host: hostName })}</a></p>
  </Box>
</div>
