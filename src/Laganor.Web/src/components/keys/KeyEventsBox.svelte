<script lang="ts">
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { actorText, eventKeyId, eventText, tinyKeyId } from '../../lib/keys';
  import { eventPageSize, type KeysPageState } from '../../lib/keysPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: KeysPageState;
  }

  let { page }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const events = $derived(page.events.data);
  const first = $derived(events === null || events.items.length === 0 ? 0 : events.offset + 1);
  const last = $derived(events === null ? 0 : events.offset + events.items.length);
</script>

<section class="box wide" aria-label={t('keys.events.title')}>
  <h2>{t('keys.events.title')}<span>{t('keys.events.aside')}</span></h2>
  {#if events === null}
    <StateMessage status={page.events.status} error={page.events.error} />
  {:else if events.items.length === 0}
    <p class="msg">{t('keys.events.none')}</p>
  {:else}
    <table class="key-events">
      <thead>
        <tr>
          <th scope="col">{t('keys.events.time')}</th>
          <th scope="col">{t('keys.events.who')}</th>
          <th scope="col">{t('keys.events.from')}</th>
          <th scope="col">{t('keys.events.event')}</th>
          <th scope="col">{t('keys.events.key')}</th>
        </tr>
      </thead>
      <tbody>
        {#each events.items as record (record.sequence)}
          {const keyId = $derived(eventKeyId(record))}
          <tr>
            <td class="mono">{formatUtcMinute(record.occurredUtc)}</td>
            <th scope="row">{actorText(record, page.users.data, kit)}</th>
            <td class="mono">{record.sourceAddress ?? t('keys.events.thisMachine')}</td>
            <td class={['wrap', { 'tx-warn': record.outcome !== 'success' }]}>{eventText(record, kit)}</td>
            <td class="mono" title={keyId}>{keyId === '' ? '' : tinyKeyId(keyId)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    <div class="status-panel">
      <div class="row">
        <div class="tb">
          <button type="button" disabled={events.offset === 0} onclick={() => void page.loadEvents(Math.max(0, events.offset - eventPageSize))}>{t('keys.events.previous')}</button>
          <button type="button" disabled={last >= events.total} onclick={() => void page.loadEvents(events.offset + eventPageSize)}>{t('keys.events.next')}</button>
        </div>
        <span class="hint inline">{t('keys.events.range', { first: i18n.number(first), last: i18n.number(last), total: i18n.number(events.total) })}</span>
      </div>
    </div>
  {/if}
</section>
