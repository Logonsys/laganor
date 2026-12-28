<script lang="ts">
  import type { NotificationChannel } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import { channelState } from '../../lib/notifications';
  import { hrefFor } from '../../lib/router.svelte';

  interface Props {
    channels: readonly NotificationChannel[] | null;
  }

  let { channels }: Props = $props();

  const sorted = $derived([...(channels ?? [])].sort((a, b) => a.name.localeCompare(b.name)));
</script>

{#if channels === null}
  {t('ov.notKnown')}
{:else if sorted.length === 0}
  {t('notify.row.none')} <a href={hrefFor({ name: 'notifications' })}>{t('notify.row.open')}</a>
{:else}
  {#each sorted as channel, index (channel.id)}{index > 0 ? ', ' : ''}{channel.name}{': '}<span class={{ 'tx-bad': channelState(channel) === 'failed' }}>{t(`notify.rowState.${channelState(channel)}`)}</span>{/each}
{/if}
