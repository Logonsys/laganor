<script lang="ts">
  import { untrack } from 'svelte';
  import { api, session } from '../../lib/app.svelte';
  import type { BackupGroup, Page } from '../../lib/api/types';
  import { copyTone, failureReason, itemTone, outcomeTone, retentionLines, shortDuration, storedSize } from '../../lib/backups';
  import { formatBytes, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { Resource } from '../../lib/resource.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';
  import { allows } from '../../lib/permissions';
  import StateMessage from '../StateMessage.svelte';
  import CatalogBox from './CatalogBox.svelte';
  import RestoresBox from './RestoresBox.svelte';

  interface Props {
    page: SourcePageState;
    canOperate: boolean;
  }

  let { page, canOperate }: Props = $props();

  const pageSize = 20;
  const groups = new Resource<Page<BackupGroup>>();
  let offset = $state(0);

  $effect(() => {
    const id = page.id;
    const from = offset;
    void page.latest.data;
    void i18n.language;
    untrack(() => void groups.load(async () => (await api.page<BackupGroup>(`/sources/${encodeURIComponent(id)}/backups`, { offset: from, limit: pageSize })).data));
  });

  const list = $derived(groups.data);
  const days = (count: number): string => t('duration.days', { count });

  function duration(milliseconds: number | null | undefined): string {
    return shortDuration(milliseconds, t, days);
  }
</script>

<div class="content">
  <RestoresBox sourceId={page.id} />
  <CatalogBox sourceId={page.id} units={(page.protection.data?.units ?? []).map((unit) => unit.unit)} {canOperate} canAdminister={allows(session.role, 'administer')} />
  <section class="box wide" aria-label={t('backups.title')}>
    <h2>{t('backups.title')}{#if list !== null}<span>{i18n.plural('backups.runsCount', list.total)}</span>{/if}</h2>
    {#if list === null}
      <StateMessage status={groups.status} error={groups.error} />
    {:else if list.total === 0}
      <p class="msg">{t('backups.none')}</p>
    {:else}
      <table class="backups">
        <thead>
          <tr>
            <th scope="col">{t('backups.taken')}</th>
            <th scope="col">{t('backups.database')}</th>
            <th scope="col">{t('backups.kind')}</th>
            <th scope="col">{t('backups.result')}</th>
            <th scope="col" class="num">{t('backups.size')}</th>
            <th scope="col" class="num">{t('backups.stored')}</th>
            <th scope="col" class="num">{t('backups.duration')}</th>
            <th scope="col">{t('backups.copies')}</th>
            <th scope="col">{t('backups.kept')}</th>
          </tr>
        </thead>
        {#each list.items as group, index (group.runId ?? `a${index}`)}
          <tbody>
            <tr class="group">
              <th scope="colgroup" colspan="9">
                {#if group.runId != null}
                  <a href={hrefFor({ name: 'source', id: page.id, tab: 'backups', runId: group.runId })}>{t('run.title', { id: group.runId })}</a>
                {:else}
                  <span>{t('backups.noRun')}</span>
                {/if}
                <span class="mono">{formatUtc(group.startedUtc)}</span>
                {#if group.outcome != null}<span class="tx-{outcomeTone(group.outcome)} strong">{t(`run.outcome.${group.outcome}`)}</span>{/if}
                {#if group.startedBy}<span class="sub">{t('backups.startedBy', { name: group.startedBy })}</span>{:else if group.trigger === 'scheduled'}<span class="sub">{t('backups.bySchedule')}</span>{/if}
                {#if group.failure}<span class="tx-bad">{group.failure.message}</span>{/if}
              </th>
            </tr>
            {#each group.items as item, row (row)}
              {const size = $derived(storedSize(item))}
              <tr>
                <td class="mono">{item.startedUtc ? formatUtc(item.startedUtc) : ''}</td>
                <th scope="row" class="mono">{item.unit}{#if canOperate && item.artifactId != null && item.unitKind === 'database' && item.copies.some((copy) => copy.state === 'committed')}<a class="rowaction" href={hrefFor({ name: 'restore', id: page.id, database: item.unit, backup: item.artifactId })} aria-label={t('backups.restoreThis', { database: item.unit, time: formatUtc(item.startedUtc) })}>{t('backups.restore')}</a>{/if}</th>
                <td>{t(`backups.kindName.${item.backupKind}`)}</td>
                <td class="tx-{itemTone(item)} strong">{t(`backups.status.${item.status ?? 'success'}`)}</td>
                <td class="num">{item.plaintextSize != null ? formatBytes(item.plaintextSize, i18n.language) : ''}</td>
                <td class="num">{size !== null ? formatBytes(size, i18n.language) : t('backups.nothingStored')}</td>
                <td class="num">{duration(item.durationMilliseconds)}</td>
                <td class="wrap">
                  {#each item.copies as copy (copy.targetId)}
                    <span class="block"><span class="nowrap">{copy.targetName ?? copy.targetId}: <span class="tx-{copyTone(copy)}">{t(`backups.copyState.${copy.state ?? 'failed'}`)}</span></span>{#if copy.lockedUntilUtc}<span class="sub block">{t('backups.lockedUntil', { date: formatUtc(copy.lockedUntilUtc) })}</span>{/if}{#if copy.reason && copy.state !== 'committed'}<span class="sub block">{copy.reason.message}</span>{/if}</span>
                  {:else}
                    {#if failureReason(item)}<span class="tx-bad">{failureReason(item)}</span>{/if}
                  {/each}
                </td>
                <td class="wrap">
                  {#each item.copies.filter((copy) => copy.retention != null) as copy (copy.targetId)}
                    {#if item.copies.length > 1}<span class="block sub">{copy.targetName ?? copy.targetId}</span>{/if}
                    {#each retentionLines(copy.retention, t) as line, n (n)}<span class="block">{line}</span>{/each}
                  {/each}
                </td>
              </tr>
            {:else}
              <tr><td colspan="9" class="wrap sub">{t('backups.nothingInRun')}</td></tr>
            {/each}
          </tbody>
        {/each}
      </table>
      <div class="pager">
        <span class="sub">{t('backups.range', { from: i18n.number(list.offset + 1), to: i18n.number(list.offset + list.items.length), total: i18n.number(list.total) })}</span>
        <div class="tb">
          <button type="button" disabled={list.offset === 0} onclick={() => (offset = Math.max(0, list.offset - pageSize))}>{t('backups.previous')}</button>
          <button type="button" disabled={list.offset + list.items.length >= list.total} onclick={() => (offset = list.offset + pageSize)}>{t('backups.next')}</button>
        </div>
      </div>
    {/if}
  </section>
</div>
