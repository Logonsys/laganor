<script lang="ts">
  import { untrack } from 'svelte';
  import RichText from '../RichText.svelte';
  import StateMessage from '../StateMessage.svelte';
  import { api } from '../../lib/app.svelte';
  import type { Page, RestoreRun } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { formatDuration, formatUtc, secondsBetween } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { Resource } from '../../lib/resource.svelte';
  import { conditionKey, outcomeTone } from '../../lib/restore';

  interface Props {
    sourceId: string;
  }

  let { sourceId }: Props = $props();

  const data = useShell();
  const pageSize = 10;
  const runs = new Resource<Page<RestoreRun>>();
  let offset = $state(0);

  const restoreStates = $derived(
    (data.operations.data?.items ?? [])
      .filter((operation) => operation.kind === 'restore')
      .map((operation) => `${operation.id}:${operation.state}`)
      .join(',')
  );

  $effect(() => {
    const from = offset;
    void restoreStates;
    void i18n.language;
    untrack(() => void runs.load(async () => (await api.page<RestoreRun>(`/sources/${encodeURIComponent(sourceId)}/restores`, { offset: from, limit: pageSize })).data));
  });

  const list = $derived(runs.data);

  function kindText(run: RestoreRun): string {
    return run.drill ? t('restores.kind.drill') : run.mode === 'replace' ? t('restores.kind.replace') : t('restores.kind.new');
  }

  function duration(run: RestoreRun): string {
    const seconds = secondsBetween(run.startedUtc, run.finishedUtc ?? null);
    return seconds === null ? '' : formatDuration(seconds, (count) => t('duration.days', { count }));
  }
</script>

<section class="box wide" aria-label={t('restores.title')}>
  <h2>{t('restores.title')}{#if list !== null && list.total > 0}<span>{i18n.plural('restores.count', list.total)}</span>{/if}</h2>
  {#if list === null}
    <StateMessage status={runs.status} error={runs.error} />
  {:else if list.total === 0}
    <p class="msg">{t('restores.none')}</p>
  {:else}
    <div class="scroll">
      <table class="restores">
        <thead>
          <tr>
            <th scope="col">{t('restores.started')}</th>
            <th scope="col">{t('restores.database')}</th>
            <th scope="col">{t('restores.kind')}</th>
            <th scope="col">{t('restores.point')}</th>
            <th scope="col">{t('restores.where')}</th>
            <th scope="col">{t('restores.result')}</th>
            <th scope="col">{t('restores.by')}</th>
            <th scope="col" class="num">{t('restores.duration')}</th>
          </tr>
        </thead>
        <tbody>
          {#each list.items as run (run.id)}
            <tr>
              <td class="mono">{formatUtc(run.startedUtc)}</td>
              <th scope="row" class="mono">{run.database}{#if run.sourceId !== sourceId}<span class="sub block">{t('restores.fromSource', { source: run.sourceName })}</span>{/if}</th>
              <td>{kindText(run)}</td>
              <td class="mono">{run.restoredPointUtc != null ? formatUtc(run.restoredPointUtc) : ''}</td>
              <td><span class="mono">{run.targetDatabase}</span><span class="sub block">{run.targetSourceName}</span></td>
              <td class="wrap">
                <span class="tx-{outcomeTone(run.outcome)} strong block">{t(`restores.outcome.${run.outcome}`)}{#if run.error != null && run.outcome !== 'succeeded'}{t('restores.reasonSeparator')}{run.error.message}{/if}</span>
                {#if run.error?.fix != null && run.outcome !== 'succeeded'}<span class="sub block">{run.error.fix}</span>{/if}
                {#if run.failedPhase != null}<span class="sub block">{t('restores.failedAt', { phase: t(`restore.phaseName.${run.failedPhase}`), step: run.failedStep ?? 1 })}</span>{/if}
                {#if run.condition != null}<span class="block"><RichText template={t(conditionKey(run.condition))} mono={{ database: run.targetDatabase, source: run.database, time: formatUtc(run.restoredPointUtc) }} plain={{ server: run.targetSourceName }} /></span>{/if}
                {#if run.checkOutcome === 'passed'}<span class="sub block">{t('restore.result.checkPassed')}</span>{:else if run.checkOutcome === 'failed'}<span class="tx-bad block">{i18n.plural('restore.result.checkFailed', run.checkErrors ?? 0)}</span>{:else if run.checkOutcome === 'not-run'}<span class="tx-warn block">{t('restore.result.checkNotRun')}</span>{/if}
              </td>
              <td class="mono">{run.startedBy}</td>
              <td class="num">{duration(run)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    </div>
    {#if list.total > pageSize}
      <div class="pager">
        <span class="sub">{t('backups.range', { from: i18n.number(list.offset + 1), to: i18n.number(list.offset + list.items.length), total: i18n.number(list.total) })}</span>
        <div class="tb">
          <button type="button" disabled={list.offset === 0} onclick={() => (offset = Math.max(0, list.offset - pageSize))}>{t('backups.previous')}</button>
          <button type="button" disabled={list.offset + list.items.length >= list.total} onclick={() => (offset = list.offset + pageSize)}>{t('backups.next')}</button>
        </div>
      </div>
    {/if}
  {/if}
</section>
