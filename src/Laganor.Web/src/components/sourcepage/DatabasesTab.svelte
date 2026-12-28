<script lang="ts">
  import { untrack } from 'svelte';
  import Box from '../Box.svelte';
  import { api } from '../../lib/app.svelte';
  import type { Units } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { formatBytes, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { Resource } from '../../lib/resource.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import { stateKey } from '../../lib/sourceForm';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';
  import { databaseRows } from '../../lib/databaseRows';

  interface Props {
    page: SourcePageState;
    canOperate: boolean;
  }

  let { page, canOperate }: Props = $props();

  const units = new Resource<Units>();

  $effect(() => {
    const id = page.id;
    if (canOperate) {
      untrack(() => void units.load(async () => (await api.get<Units>(`/sources/${encodeURIComponent(id)}/units`)).data));
    }
  });

  const source = $derived(page.source.data);
  const protection = $derived(page.protection.data);
  const rows = $derived(databaseRows(units.data?.units ?? null, protection?.units ?? [], source));
  const selected = $derived(rows.filter((row) => row.selected).length);
  const failure = $derived(units.status === 'error' ? describeError(units.error, t) : null);
  const detailLabel = $derived(units.data?.detailLabel ?? null);

  function stateText(state: string | null | undefined): string {
    if (state == null) {
      return '';
    }
    const key = `database.state.${stateKey(state)}`;
    return i18n.has(key) ? t(key) : state;
  }
</script>

<div class="content">
  <Box title={t('databases.title')} aside={units.data !== null ? t('addSource.databases.count', { found: i18n.number(rows.length), selected: i18n.number(selected) }) : undefined} wide>
    {#if source !== null}
      <dl>
        <dt>{t('databases.scope')}</dt>
        <dd>{t(`source.selection.${source.databases.mode}`)}</dd>
        <dt>{t('source.systemDatabases')}</dt>
        <dd>{source.databases.includeSystemDatabases ? t('source.included') : t('source.notIncluded')}</dd>
      </dl>
    {/if}
    {#if !canOperate}
      <p class="msg sep">{t('databases.operatorOnly')}</p>
    {:else if units.status === 'loading'}
      <p class="msg sep" role="status">{t('databases.loading')}</p>
    {:else if failure !== null}
      <p class="msg err sep" role="alert">{t('databases.unreachable')} {failure.title}{#if failure.code}<span class="code mono">{failure.code}</span>{/if}</p>
    {/if}
    {#if rows.length > 0}
      <table class="sep">
        <thead>
          <tr>
            <th scope="col">{t('addSource.databases.database')}</th>
            <th scope="col">{t('addSource.databases.state')}</th>
            <th scope="col" class="num">{t('addSource.databases.size')}</th>
            {#if detailLabel != null}<th scope="col">{detailLabel}</th>{/if}
            <th scope="col">{t('databases.inBackup')}</th>
            <th scope="col">{t('databases.lastBackup')}</th>
            <th scope="col" class="num">{t('databases.points')}</th>
            {#if canOperate}<th scope="col"><span class="sr-only">{t('databases.actions')}</span></th>{/if}
          </tr>
        </thead>
        <tbody>
          {#each rows as row (row.name)}
            <tr>
              <th scope="row" class="mono">{row.name}{#if row.system}<span class="sub">{' '}{t('databases.system')}</span>{/if}</th>
              <td class={{ 'tx-warn': row.online === false }}>{row.state === null ? t('databases.unknown') : stateText(row.state)}</td>
              <td class="num">{row.sizeBytes == null ? t('databases.unknown') : row.sizeBytes > 0 ? formatBytes(row.sizeBytes, i18n.language) : t('addSource.databases.sizeUnknown')}</td>
              {#if detailLabel != null}<td>{row.detailText ?? ''}</td>{/if}
              <td>{row.selected === null ? t('databases.unknown') : row.selected ? t('state.yes') : t('state.no')}</td>
              <td>{#if row.latestUtc}<a class="mono" href={hrefFor({ name: 'source', id: page.id, tab: 'backups' })}>{formatUtc(row.latestUtc)}</a>{:else}<span class="sub">{t('databases.never')}</span>{/if}</td>
              <td class="num">{i18n.number(row.restorePoints)}</td>
              {#if canOperate}<td class="action">{#if row.restorePoints > 0}<a href={hrefFor({ name: 'restore', id: page.id, database: row.name, backup: null })} aria-label={t('databases.restoreThis', { database: row.name })}>{t('databases.restore')}</a>{/if}</td>{/if}
            </tr>
          {/each}
        </tbody>
      </table>
    {:else if units.status === 'ready' || !canOperate}
      <p class="msg sep">{t('databases.none')}</p>
    {/if}
  </Box>
</div>
