<script lang="ts">
  import { onDestroy, onMount, untrack } from 'svelte';
  import ChecksBox from '../components/source/ChecksBox.svelte';
  import ConnectionBox from '../components/source/ConnectionBox.svelte';
  import DatabasesBox from '../components/source/DatabasesBox.svelte';
  import EngineBox from '../components/source/EngineBox.svelte';
  import StagingBox from '../components/source/StagingBox.svelte';
  import { doneOf } from '../lib/actionResult';
  import { api, session } from '../lib/app.svelte';
  import { flashOn } from '../lib/flash.svelte';
  import type { Machine } from '../lib/api/types';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { allows } from '../lib/permissions';
  import { hrefFor, paths, router } from '../lib/router.svelte';
  import { SourceDraftState } from '../lib/sourceDraft.svelte';
  import { effectiveIdentifier, emptyForm, isDirty, type SourceForm } from '../lib/sourceForm';
  import { stagingDefault } from '../lib/stagingPath';

  interface Props {
    editId: string | null;
  }

  let { editId }: Props = $props();

  const data = useShell();
  const engines = $derived(data.engines.data ?? []);
  const source = new SourceDraftState(() => data.engines.data ?? [], t);
  let initial: SourceForm = emptyForm(null);
  let machine = $state<Machine | null>(null);
  let confirming = $state(false);
  let saved = false;
  let opening = $state(false);
  let openFailed = $state(false);

  const administrator = $derived(allows(session.role, 'administer'));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const existing = $derived((data.sources.data ?? []).map((source) => source.id).filter((id) => id !== editId));
  const editedName = $derived(editId === null ? null : ((data.sources.data ?? []).find((item) => item.id === editId)?.name ?? editId));
  const backHref = $derived(editId === null ? paths.host : hrefFor({ name: 'source', id: editId }));
  const identifier = $derived(effectiveIdentifier(source.form, existing));
  const defaultAgent = $derived(stagingDefault(data.system.data, identifier));

  $effect(() => {
    const list = data.engines.data;
    if (list !== null && list.length > 0 && source.form.engine === '' && !opening && !openFailed) {
      untrack(() => {
        if (editId === null) {
          source.start(list[0] ?? null);
          initial = source.form;
          return;
        }
        if (!administrator) {
          return;
        }
        opening = true;
        void source.open(editId).then((opened) => {
          opening = false;
          openFailed = !opened;
          initial = source.form;
        });
      });
    }
  });

  let language = i18n.language;

  $effect(() => {
    const current = i18n.language;
    if (current !== language) {
      language = current;
      untrack(() => void source.refreshTexts());
    }
  });

  onMount(() => {
    if (administrator) {
      void api
        .get<Machine>('/system/machine')
        .then((response) => (machine = response.data))
        .catch(() => undefined);
    }
  });

  onDestroy(() => {
    if (!saved) {
      void source.discard();
    }
  });

  function cancel(): void {
    if (editId === null ? isDirty(source.form, initial) || source.draft !== null : JSON.stringify(source.form) !== JSON.stringify(initial)) {
      confirming = true;
      return;
    }
    if (editId !== null) {
      void source.discard();
    }
    router.navigate(backHref);
  }

  async function discard(): Promise<void> {
    confirming = false;
    await source.discard();
    router.navigate(backHref);
  }

  async function save(enable: boolean): Promise<void> {
    const created = await source.save(enable);
    if (created !== null) {
      saved = true;
      await data.loadInventory();
      const name = created.name;
      const key = editId !== null ? 'source.savedChanges' : created.enabled ? 'source.savedEnabled' : 'source.savedDisabled';
      const href = hrefFor({ name: 'source', id: created.id });
      flashOn(href, doneOf(() => t('result.saved'), () => t(key, { name })));
      router.navigate(href);
    }
  }
</script>

<svelte:head>
  <title>{editedName === null ? t('addSource.title') : t('editSource.title', { name: editedName })} - Laganor</title>
</svelte:head>

<div class="obj">
  <div class="ohead">
    <nav aria-label={t('pane.breadcrumb')}>
      <ol class="crumb mono">
        <li><a href={paths.host}>{hostName}</a></li>
        {#if source.engine !== null}<li><span>{source.engine.displayName}</span></li>{/if}
        {#if editId !== null && editedName !== null}
          <li><a href={hrefFor({ name: 'source', id: editId })}>{editedName}</a></li>
          <li><span aria-current="page">{t('editSource.crumb')}</span></li>
        {:else}
          <li><span aria-current="page">{t('addSource.newSource')}</span></li>
        {/if}
      </ol>
    </nav>
    {#if editedName === null}
      <div class="title"><h1>{t('addSource.title')}</h1><span class="desc">{t('addSource.description')}</span></div>
    {:else}
      <div class="title"><h1>{t('editSource.title', { name: editedName })}</h1><span class="desc">{t('editSource.description')}</span></div>
    {/if}
  </div>
  <div class="tb"><button type="button" onclick={cancel}>{t('addSource.cancel')}</button></div>
</div>
{#if confirming}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="s-discard-text">
    <span id="s-discard-text">{editId === null ? t('addSource.discard.text') : t('editSource.discard')}</span>
    <div class="tb">
      <button type="button" class="pri" onclick={() => void discard()}>{t('addSource.discard.confirm')}</button>
      <button type="button" onclick={() => (confirming = false)}>{t('addSource.discard.keep')}</button>
    </div>
  </div>
{/if}
{#if !administrator}
  <div class="content single"><p class="msg">{t('addSource.administratorsOnly')}</p></div>
{:else if editId !== null && source.draft === null}
  <div class="content single">
    {#if openFailed}
      <p class="msg err" role="alert">{source.failure?.error.title ?? t('editSource.openFailed')}{#if source.failure?.error.code}<span class="code mono">{source.failure.error.code}</span>{/if}</p>
    {:else}
      <p class="msg" role="status">{t('editSource.opening')}</p>
    {/if}
  </div>
{:else}
  <form class="content boxes" aria-label={t('addSource.title')} novalidate onsubmit={(event) => event.preventDefault()}>
    <EngineBox {source} {engines} {existing} locked={editId !== null} />
    <ConnectionBox {source} {machine} />
    <DatabasesBox {source} />
    <StagingBox {source} {defaultAgent} {machine} />
    <ChecksBox {source} canAdminister={administrator} editing={editId !== null} onsave={save} />
  </form>
{/if}
