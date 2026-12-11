<script lang="ts">
  import Enrolment from '../components/Enrolment.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import { useShell } from '../lib/context';
  import { t } from '../lib/i18n.svelte';
  import { hrefFor } from '../lib/router.svelte';

  const data = useShell();
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('security.title'), href: hrefFor({ name: 'security' }) }, { label: t('security.authenticator') }]}
  title={t('authenticator.title')}
  description={t('authenticator.description')}
  tabsLabel={t('security.sections')}
  tabHref={hrefFor({ name: 'authenticator' })} />

<div class="content measure">
  <Enrolment {hostName} doneHref={hrefFor({ name: 'security' })} />
</div>
