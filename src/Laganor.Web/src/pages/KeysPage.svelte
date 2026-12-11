<script lang="ts">
  import { onDestroy, onMount, tick, untrack } from 'svelte';
  import Box from '../components/Box.svelte';
  import FlashResult from '../components/FlashResult.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import EscrowBox from '../components/keys/EscrowBox.svelte';
  import KeyEventsBox from '../components/keys/KeyEventsBox.svelte';
  import KeysBox from '../components/keys/KeysBox.svelte';
  import LostBox from '../components/keys/LostBox.svelte';
  import RotationBox from '../components/keys/RotationBox.svelte';
  import SelectedKeyBox from '../components/keys/SelectedKeyBox.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { headerState } from '../lib/keys';
  import { KeysPageState } from '../lib/keysPage.svelte';
  import { canReadKeys } from '../lib/permissions';
  import { intervals, startPolling, type Poller } from '../lib/polling';
  import { hrefFor } from '../lib/router.svelte';

  interface Props {
    id: string | null;
  }

  let { id }: Props = $props();

  const data = useShell();
  const page = new KeysPageState();
  const allowed = $derived(canReadKeys(session.role));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const summary = $derived(page.summary.data);
  const state = $derived(summary === null ? null : headerState(summary));
  let poller: Poller | null = null;

  $effect(() => {
    const requested = id;
    untrack(() => {
      page.requested = requested;
    });
  });

  onMount(() => {
    if (allowed) {
      void page.load();
      poller = startPolling(() => page.refresh(), intervals.inventory);
    }
  });

  onDestroy(() => {
    poller?.stop();
  });

  async function changed(): Promise<void> {
    await Promise.all([page.afterChange(), data.refreshKeys()]);
  }

  async function open(panel: 'export' | 'import' | 'rotate', target: string): Promise<void> {
    page.panel = panel;
    await tick();
    document.getElementById(target)?.scrollIntoView({ block: 'nearest' });
    document.getElementById(target)?.focus();
  }

  async function confirmCopy(): Promise<void> {
    page.panel = null;
    page.focusConfirm += 1;
    await tick();
    document.getElementById('k-escrow')?.scrollIntoView({ block: 'nearest' });
  }

  const description = $derived(
    summary === null
      ? undefined
      : [
          i18n.plural('keys.count.active', summary.activeKeys),
          i18n.plural('keys.count.retired', summary.retiredKeys),
          i18n.plural('keys.count.backups', summary.backups)
        ].join(', ')
  );
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.encryptionKeys') }]}
  title={t('tree.encryptionKeys')}
  stateText={state === null ? undefined : t(state.key)}
  stateTone={state?.tone ?? 'calm'}
  {description}
  tabsLabel={t('keys.sections')}
  tabHref={hrefFor({ name: 'keys' })}
  tabs={[]}>
  {#snippet toolbar()}
    {#if allowed}
      <button type="button" class="pri" disabled={page.selected === null} onclick={() => void confirmCopy()}>{t('keys.toolbar.confirm')}</button>
      <button type="button" disabled={page.selected === null} onclick={() => void open('export', 'k-pp')}>{t('keys.toolbar.export')}</button>
      <button type="button" disabled={page.active === null} onclick={() => void open('rotate', 'k-rotate-confirm')}>{t('keys.toolbar.rotate')}</button>
      <button type="button" onclick={() => void open('import', 'k-import-file')}>{t('keys.toolbar.import')}</button>
    {/if}
  {/snippet}
</PaneHeader>

<div class="content boxes keys">
  <FlashResult />
  {#if !allowed}
    <Box title={t('tree.encryptionKeys')} wide empty emptyText={t('key.administratorsOnly')} />
  {:else}
    <KeysBox {page} onchanged={changed} />
    <LostBox {page} />
    <EscrowBox {page} {hostName} onchanged={changed} />
    <RotationBox {page} onchanged={changed} />
    <SelectedKeyBox {page} />
    <KeyEventsBox {page} />
  {/if}
</div>
