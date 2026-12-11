<script lang="ts">
  import type { RestorePlacement } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import type { RestorePageState } from '../../lib/restorePage.svelte';

  interface Props {
    page: RestorePageState;
    locked: boolean;
  }

  let { page, locked }: Props = $props();

  const options = $derived(page.options.data);
  const capabilities = $derived(options?.capabilities ?? null);
  const form = $derived(page.form);
  const evaluation = $derived(page.current ? page.evaluation : null);
  const servers = $derived(options?.servers ?? []);
  const target = $derived(servers.find((server) => server.id === (form.targetSourceId === '' ? options?.sourceId : form.targetSourceId)) ?? null);
  const placements = $derived(capabilities?.filePlacements ?? []);
  const canReplace = $derived((options?.canReplace ?? false) && (capabilities?.replace ?? false));

  function issue(field: string): string | null {
    return evaluation?.fieldErrors.find((error) => error.field === field)?.message ?? null;
  }

  function serverLabel(server: (typeof servers)[number]): string {
    const base = t('restore.where.serverOption', { name: server.name, host: server.host });
    return server.current ? t('restore.where.thisSource', { server: base }) : server.enabled ? base : t('restore.where.disabledSource', { server: base });
  }
</script>

<section class="box" aria-label={t('restore.where.title')}>
  <h2>{t('restore.where.title')}</h2>
  <fieldset class="plain" disabled={locked}>
    <legend class="sr-only">{t('restore.where.title')}</legend>
    <div class="f">
      <label for="r-srv">{t('restore.where.server')}</label>
      <div class="stack">
        <select id="r-srv" class="narrow" value={form.targetSourceId === '' ? (options?.sourceId ?? '') : form.targetSourceId} onchange={(event) => page.update({ targetSourceId: event.currentTarget.value === options?.sourceId ? '' : event.currentTarget.value })}>
          {#each servers as server (server.id)}<option value={server.id}>{serverLabel(server)}</option>{/each}
        </select>
        {#if target !== null && !target.current}<span class="hint">{t('restore.where.otherServerHint', { server: target.name })}</span>{:else if servers.length === 1}<span class="hint">{t('restore.where.onlyServer')}</span>{/if}
      </div>
      {#if issue('targetSourceId') !== null}<p class="error">{issue('targetSourceId')}</p>{/if}

      <span id="r-mode">{t('restore.where.restoreAs')}</span>
      <div class="stack modes" role="radiogroup" aria-labelledby="r-mode">
        <label class="opt"><input type="radio" name="r-mode" value="new-database" checked={form.mode === 'new-database'} onchange={() => page.update({ mode: 'new-database' })} />{t('restore.where.newDatabase')}</label>
        {#if form.mode === 'new-database'}
          <div class="indent stack">
            <label class="inline-label" for="r-name">{t('restore.where.name')}</label>
            <input id="r-name" type="text" class="mono narrow" autocomplete="off" spellcheck="false" value={form.newName} aria-invalid={issue('newName') !== null} aria-describedby="r-name-hint" oninput={(event) => page.update({ newName: event.currentTarget.value, nameEdited: true })} />
            {#if issue('newName') !== null}
              <span class="error-line" role="alert">{issue('newName')}</span>
            {:else}
              <span class="hint" id="r-name-hint">{t('restore.where.nameHint', { server: target?.name ?? '' })}</span>
            {/if}
          </div>
        {/if}
        <label class="opt" class:off={!canReplace}>
          <input type="radio" name="r-mode" value="replace" checked={form.mode === 'replace'} disabled={!canReplace} aria-describedby="r-replace-hint" onchange={() => page.update({ mode: 'replace' })} />
          <span>{t('restore.where.replace')}{' '}<span class="mono">{form.database}</span></span>
        </label>
        <span class="indent hint" class:tx-warn={form.mode === 'replace'} class:strong={form.mode === 'replace'} id="r-replace-hint">
          {#if !(capabilities?.replace ?? false)}{capabilities?.replaceReason?.message ?? ''}{:else if !(options?.canReplace ?? false)}{t('restore.where.replaceAdministrators')}{:else}{t('restore.where.replaceHint')}{/if}
        </span>
        {#if issue('mode') !== null}<span class="indent error-line" role="alert">{issue('mode')}</span>{/if}
      </div>

      {#if placements.length > 0}
        <label for="r-files">{t('restore.where.files')}</label>
        <div class="stack">
          <select id="r-files" class="narrow" value={form.placement} onchange={(event) => page.update({ placement: event.currentTarget.value as RestorePlacement })}>
            {#each placements as placement (placement)}<option value={placement}>{t(`restore.where.placement.${placement}`)}</option>{/each}
          </select>
          {#if form.placement !== 'chosen' && evaluation?.dataFolder != null}
            <span class="hint">{t('restore.where.foldersHint')}{' '}<span class="mono path">{evaluation.dataFolder}</span>{#if evaluation.logFolder != null && evaluation.logFolder !== evaluation.dataFolder}{t('restore.where.logFolderHint')}{' '}<span class="mono path">{evaluation.logFolder}</span>{/if}</span>
          {:else if form.placement !== 'chosen'}
            <span class="hint">{t(`restore.where.placementHint.${form.placement}`)}</span>
          {/if}
        </div>
        {#if form.placement === 'chosen'}
          <label for="r-data">{t('restore.where.dataFolder')}</label>
          <div class="stack">
            <input id="r-data" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.dataFolder} aria-invalid={issue('dataFolder') !== null} oninput={(event) => page.update({ dataFolder: event.currentTarget.value })} />
            <span class="hint">{t('restore.where.dataFolderHint', { server: target?.name ?? '' })}</span>
          </div>
          {#if issue('dataFolder') !== null}<p class="error">{issue('dataFolder')}</p>{/if}
          <label for="r-log">{t('restore.where.logFolder')}</label>
          <div class="stack">
            <input id="r-log" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.logFolder} aria-invalid={issue('logFolder') !== null} oninput={(event) => page.update({ logFolder: event.currentTarget.value })} />
            <span class="hint">{t('restore.where.logFolderEmptyHint')}</span>
          </div>
          {#if issue('logFolder') !== null}<p class="error">{issue('logFolder')}</p>{/if}
        {/if}
      {:else if capabilities?.filePlacementReason != null}
        <span>{t('restore.where.files')}</span>
        <span class="value sub">{capabilities.filePlacementReason.message}</span>
      {/if}
    </div>
  </fieldset>
</section>
