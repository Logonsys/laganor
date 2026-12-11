<script lang="ts">
  import { untrack } from 'svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import StateMessage from '../components/StateMessage.svelte';
  import WhatBox from '../components/restore/WhatBox.svelte';
  import PlanBox from '../components/restore/PlanBox.svelte';
  import WhereBox from '../components/restore/WhereBox.svelte';
  import OptionsBox from '../components/restore/OptionsBox.svelte';
  import StartBox from '../components/restore/StartBox.svelte';
  import RestoreStatus from '../components/restore/RestoreStatus.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { engineName } from '../lib/names';
  import { allows } from '../lib/permissions';
  import { hrefFor, paths } from '../lib/router.svelte';
  import { evaluateDelay, RestorePageState } from '../lib/restorePage.svelte';

  interface Props {
    id: string;
    database: string | null;
    backup: string | null;
  }

  let { id, database, backup }: Props = $props();

  const data = useShell();
  const page = new RestorePageState(untrack(() => id), untrack(() => ({ database, backup })), data, t);
  const canOperate = $derived(allows(session.role, 'operate'));

  let loaded = false;
  $effect(() => {
    const operate = canOperate;
    untrack(() => {
      if (operate && !loaded) {
        loaded = true;
        void page.load();
      }
    });
  });

  let seenLanguage = untrack(() => i18n.language);
  $effect(() => {
    const language = i18n.language;
    untrack(() => {
      if (language !== seenLanguage) {
        seenLanguage = language;
        void page.load().then(() => page.reevaluate());
      }
    });
  });

  $effect(() => {
    const key = page.evaluationKey();
    if (key === null) {
      return;
    }
    const timer = setTimeout(() => void page.evaluate(key), evaluateDelay);
    return () => clearTimeout(timer);
  });

  const source = $derived(data.sources.data?.find((entry) => entry.id === id) ?? null);
  const options = $derived(page.options.data);
  const engine = $derived(source === null ? '' : engineName(source.engine, data.engines.data));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const sourceHref = $derived(hrefFor({ name: 'source', id }));
  const crumbs = $derived([{ label: hostName, href: paths.host }, { label: engine }, { label: source?.name ?? id, href: sourceHref }, { label: t('restore.crumb') }]);
  const operation = $derived(page.operationId === null ? null : (data.operations.data?.items.find((item) => item.id === page.operationId) ?? null));
  const locked = $derived(page.started);
</script>

<PaneHeader {crumbs} title={t('restore.title')} description={t('restore.nothingChanges')} tabsLabel={t('restore.title')} tabHref={sourceHref} tabs={[]}>
  {#snippet toolbar()}
    <a class="button-link" href={sourceHref}>{page.started ? t('restore.close') : t('restore.cancel')}</a>
  {/snippet}
</PaneHeader>

{#if page.started}
  <RestoreStatus {page} {operation} {data} />
{/if}

{#if !canOperate}
  <div class="content"><p class="msg">{t('restore.operatorOnly')}</p></div>
{:else if options === null}
  <div class="content"><StateMessage status={page.options.status} error={page.options.error} /></div>
{:else if !options.restorable}
  <div class="content"><p class="msg">{options.notRestorableReason?.message ?? ''}</p></div>
{:else if options.databases.length === 0}
  <div class="content">
    <section class="box wide" aria-label={t('restore.nothing.title')}>
      <h2>{t('restore.nothing.title')}</h2>
      <p class="msg">{t('restore.nothing.text')}</p>
      <div class="tb pad"><a class="button-link" href={hrefFor({ name: 'source', id, tab: 'backups' })}>{t('restore.nothing.backups')}</a></div>
    </section>
  </div>
{:else}
  <form class="content boxes restore" aria-label={t('restore.formLabel')} onsubmit={(event) => event.preventDefault()}>
    <WhatBox {page} {locked} />
    <PlanBox {page} {locked} />
    <WhereBox {page} {locked} />
    <OptionsBox {page} {locked} />
    <StartBox {page} {locked} />
  </form>
{/if}
