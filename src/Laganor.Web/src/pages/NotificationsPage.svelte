<script lang="ts">
  import { onDestroy, onMount, tick } from 'svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import ChannelsBox from '../components/notifications/ChannelsBox.svelte';
  import DeliveriesBox from '../components/notifications/DeliveriesBox.svelte';
  import HeartbeatBox from '../components/notifications/HeartbeatBox.svelte';
  import MailServerBox from '../components/notifications/MailServerBox.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { channelState } from '../lib/notifications';
  import { NotificationsPageState } from '../lib/notificationsPage.svelte';
  import { allows } from '../lib/permissions';
  import { intervals, startPolling, type Poller } from '../lib/polling';
  import { hrefFor } from '../lib/router.svelte';

  const data = useShell();
  const page = new NotificationsPageState();
  const administrator = $derived(allows(session.role, 'administer'));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const channels = $derived(data.notificationChannels.data);
  const off = $derived((channels ?? []).filter((channel) => !channel.enabled).length);
  const failing = $derived((channels ?? []).filter((channel) => channelState(channel) === 'failed').length);
  let poller: Poller | null = null;
  let language = i18n.language;

  onMount(() => {
    void page.load();
    poller = startPolling(() => Promise.all([page.loadDeliveries(), page.loadHeartbeatStatus()]).then(() => undefined), intervals.inventory);
  });

  onDestroy(() => {
    poller?.stop();
  });

  $effect(() => {
    if (i18n.language !== language) {
      language = i18n.language;
      void page.loadDeliveries();
      void page.loadHeartbeatStatus();
    }
  });

  async function changed(): Promise<void> {
    await Promise.all([data.refreshNotifications(), page.loadDeliveries()]);
  }

  async function add(): Promise<void> {
    page.editingId = null;
    page.adding = true;
    await tick();
    document.getElementById('n-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('n-name')?.focus();
  }

  const description = $derived(
    channels === null
      ? undefined
      : channels.length === 0
        ? t('notify.description.none')
        : [i18n.plural('notify.count.channels', channels.length), ...(off > 0 ? [i18n.plural('notify.count.off', off)] : [])].join(', ')
  );
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.administration') }, { label: t('tree.notifications') }]}
  title={t('tree.notifications')}
  stateText={channels === null || channels.length === 0 ? undefined : failing > 0 ? i18n.plural('notify.state.failing', failing) : undefined}
  stateTone="warn"
  {description}
  tabsLabel={t('notify.sections')}
  tabHref={hrefFor({ name: 'notifications' })}>
  {#snippet toolbar()}
    {#if administrator}
      <button type="button" class="pri" disabled={page.options.data === null} onclick={() => void add()}>{t('notify.toolbar.add')}</button>
    {/if}
  {/snippet}
</PaneHeader>

<div class="content boxes notifications">
  <MailServerBox {page} {administrator} />
  <ChannelsBox {page} {administrator} onchanged={changed} />
  <HeartbeatBox {page} {administrator} />
  <DeliveriesBox {page} />
</div>
