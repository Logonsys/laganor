<script lang="ts">
  import { useShell } from '../../lib/context';
  import { formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { deliveryReason } from '../../lib/notifications';
  import { deliveryPageSize, type NotificationsPageState } from '../../lib/notificationsPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: NotificationsPageState;
  }

  let { page }: Props = $props();

  const data = useShell();
  const deliveries = $derived(page.deliveries.data);
  const sourceNames = $derived(new Map((data.sources.data ?? []).map((source) => [source.id, source.name])));
</script>

<section class="box wide" aria-label={t('notify.log.title')}>
  <h2>{t('notify.log.title')}<span>{t('notify.log.aside')}</span></h2>
  {#if deliveries === null}
    <StateMessage status={page.deliveries.status} error={page.deliveries.error} />
  {:else if deliveries.items.length === 0}
    <p class="msg">{t('notify.log.none')}</p>
  {:else}
    <table class="deliveries">
      <thead>
        <tr>
          <th scope="col">{t('notify.log.col.time')}</th>
          <th scope="col">{t('notify.log.col.channel')}</th>
          <th scope="col">{t('notify.log.col.event')}</th>
          <th scope="col">{t('notify.log.col.source')}</th>
          <th scope="col">{t('notify.log.col.result')}</th>
          <th scope="col" class="num">{t('notify.log.col.attempts')}</th>
        </tr>
      </thead>
      <tbody>
        {#each deliveries.items as delivery (delivery.id)}
          <tr>
            <td class="mono">{formatUtc(delivery.finishedUtc)}</td>
            <th scope="row" class="wrap">{delivery.channelName}</th>
            <td class="wrap">{i18n.has(`notify.event.${delivery.eventKind}`) ? t(`notify.event.${delivery.eventKind}`) : delivery.eventKind}</td>
            <td class="wrap">{delivery.sourceId == null ? t('users.notApplicable') : (sourceNames.get(delivery.sourceId) ?? delivery.sourceId)}</td>
            {#if delivery.outcome === 'delivered'}
              <td class="wrap">{t('notify.log.delivered')}</td>
            {:else}
              <td class="wrap tx-bad">{t('notify.log.failed', { reason: deliveryReason(delivery) })}</td>
            {/if}
            <td class="num mono">{i18n.number(delivery.attempts)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    {#if deliveries.total > deliveryPageSize}
      <p class="msg sep">{t('notify.log.more', { shown: i18n.number(deliveries.items.length), total: i18n.number(deliveries.total) })}</p>
    {/if}
  {/if}
</section>
