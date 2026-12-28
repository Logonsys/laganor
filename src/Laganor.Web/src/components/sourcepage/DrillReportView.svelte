<script lang="ts">
  import StateMessage from '../StateMessage.svelte';
  import type { DrillItem } from '../../lib/api/types';
  import { drillCsv, drillCsvName } from '../../lib/drill';
  import type { DrillPageState } from '../../lib/drillPage.svelte';
  import { saveText } from '../../lib/download';
  import { formatBytes, formatDuration, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { longMinutes, type TextKit } from '../../lib/jobs';
  import { hrefFor } from '../../lib/router.svelte';

  interface Props {
    drill: DrillPageState;
    runId: number;
    sourceId: string;
  }

  let { drill, runId, sourceId }: Props = $props();

  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const report = $derived(drill.report.data !== null && drill.report.data.run.id === runId ? drill.report.data : null);
  const printedUtc = $derived(new Date());

  function duration(ms: number | null | undefined): string {
    return ms == null ? t('drill.none') : formatDuration(ms / 1000, (count) => t('duration.days', { count }));
  }

  function age(seconds: number | null | undefined): string {
    if (seconds == null) {
      return t('drill.none');
    }
    return seconds < 60 ? t('drill.age.underMinute') : longMinutes(Math.floor(seconds / 60), kit);
  }

  function tone(outcome: string): string {
    return outcome === 'failed' || outcome === 'timed-out' ? 'tx-bad' : outcome === 'completed-with-errors' || outcome === 'skipped' || outcome === 'cancelled' ? 'tx-warn' : '';
  }

  function checkText(item: DrillItem): string {
    if (item.checkOutcome == null || item.checkOutcome === 'not-run') {
      return t('drill.check.notRun');
    }
    return item.checkOutcome === 'failed' && item.checkErrors != null ? t('drill.check.failedCount', { count: i18n.number(item.checkErrors) }) : t(`drill.check.${item.checkOutcome}`);
  }

  function cleanup(item: DrillItem): string {
    if (item.condition == null) {
      return t('drill.none');
    }
    return t(`drill.condition.${item.condition}`);
  }

  function download(): void {
    if (report !== null) {
      saveText(drillCsvName(report), drillCsv(report), 'text/csv');
    }
  }
</script>

<div class="content boxes">
  <section class="box wide" aria-labelledby="drill-report-title">
    <h2 id="drill-report-title">{t('drill.reportTitle')}{#if report !== null}<span class="mono">{formatUtc(report.run.startedUtc)}</span>{/if}</h2>
    <div class="tb padded">
      <a class="button-link" href={hrefFor({ name: 'source', id: sourceId, tab: 'drills' })}>{t('drill.back')}</a>
      {#if report !== null}
        <button type="button" onclick={() => window.print()}>{t('drill.print')}</button>
        <button type="button" onclick={download}>{t('drill.csv')}</button>
      {/if}
    </div>
    {#if report === null}
      <StateMessage status={drill.report.status} error={drill.report.error} />
    {:else}
      {const run = $derived(report.run)}
      <dl>
        <dt>{t('drill.col.outcome')}</dt>
        <dd><strong class={tone(run.outcome)}>{t(`drill.outcome.${run.outcome}`)}</strong> {#if run.outcome !== 'running'}{i18n.plural('drill.latest.text', run.databases, { passed: run.passed })}{/if}{#if run.error} <span class="tx-bad">{run.error.message}</span>{/if}</dd>
        <dt>{t('drill.col.started')}</dt>
        <dd class="mono">{run.finishedUtc == null ? formatUtc(run.startedUtc) : t('drill.span', { from: formatUtc(run.startedUtc), to: formatUtc(run.finishedUtc) })}</dd>
        <dt>{t('drill.col.startedBy')}</dt>
        <dd>{run.trigger === 'schedule' ? t('drill.trigger.schedule') : run.startedBy}</dd>
        <dt>{t('drill.col.target')}</dt>
        <dd>{run.targetSourceName}</dd>
        <dt>{t('drill.field.databases')}</dt>
        <dd>{t(`drill.selection.${run.selection}`)}</dd>
        <dt>{t('drill.field.check')}</dt>
        <dd>{run.check ? (report.checkName ?? t('drill.field.checkGeneric')) : t('drill.check.off')}</dd>
        <dt>{t('drill.field.maxHours')}</dt>
        <dd>{i18n.plural('jobs.long.hours', run.maxHours)}</dd>
        <dt>{t('drill.col.longest')}</dt>
        <dd class="mono">{duration(run.longestMs)}</dd>
      </dl>
      <table>
        <caption class="sr-only">{t('drill.reportTitle')}</caption>
        <thead>
          <tr>
            <th scope="col">{t('drill.col.database')}</th>
            <th scope="col">{t('drill.col.outcome')}</th>
            <th scope="col">{t('drill.col.point')}</th>
            <th scope="col" class="num">{t('drill.col.total')}</th>
            <th scope="col">{t('drill.col.check')}</th>
            <th scope="col">{t('drill.col.cleanup')}</th>
          </tr>
        </thead>
        <tbody>
          {#each report.items as item (item.database)}
            <tr>
              <th scope="row"><span class="mono">{item.database}</span>{#if item.drillDatabase != null}<span class="hint block mono">{item.drillDatabase}</span>{/if}</th>
              <td class={tone(item.outcome)}>{t(`drill.item.${item.outcome}`)}</td>
              <td class="wrap"><span class="mono">{item.restoredPointUtc == null ? t('drill.none') : formatUtc(item.restoredPointUtc)}</span>{#if item.pointAgeSeconds != null}<span class="hint block">{t('drill.ageOf', { age: age(item.pointAgeSeconds) })}</span>{/if}</td>
              <td class="num wrap"><span class="mono">{duration(item.totalMs)}</span>{#if item.totalMs != null}<span class="hint block">{t('drill.phases', { download: duration(item.downloadMs), restore: duration(item.restoreMs), check: duration(item.checkMs) })}{#if item.downloadBytes != null}, {formatBytes(item.downloadBytes, i18n.language)}{/if}</span>{/if}</td>
              <td>{checkText(item)}</td>
              <td>{cleanup(item)}</td>
            </tr>
            {#if item.error != null || item.steps.length > 0 || item.acknowledged.length > 0}
              <tr class="row-detail">
                <td colspan="6">
                  {#if item.error != null}
                    <p class="error-line"><span class="tx-bad">{item.error.message}</span><span class="code mono">{item.error.code}</span></p>
                    {#if item.error.fix}<p class="hint">{item.error.fix}</p>{/if}
                  {/if}
                  {#if item.steps.length > 0}
                    <p class="hint">{t('drill.usedBackups')} {#each item.steps as step, index (step.artifactId)}{index > 0 ? ', ' : ''}<span class="mono">{t(`backups.kindName.${step.kind}`)} {formatUtc(step.takenUtc)}</span>{/each}</p>
                  {/if}
                  {#if item.acknowledged.length > 0}<p class="hint">{t('drill.acknowledged', { checks: item.acknowledged.join(', ') })}</p>{/if}
                </td>
              </tr>
            {/if}
          {/each}
        </tbody>
      </table>

      <section class="print-sheet" aria-hidden="true">
        <h1>{t('drill.sheet.title', { source: run.sourceId })}</h1>
        <dl>
          <dt>{t('drill.col.outcome')}</dt>
          <dd>{t(`drill.outcome.${run.outcome}`)}, {i18n.plural('drill.latest.text', run.databases, { passed: run.passed })}</dd>
          <dt>{t('drill.col.started')}</dt>
          <dd>{run.finishedUtc == null ? formatUtc(run.startedUtc) : t('drill.span', { from: formatUtc(run.startedUtc), to: formatUtc(run.finishedUtc) })}</dd>
          <dt>{t('drill.col.startedBy')}</dt>
          <dd>{run.trigger === 'schedule' ? t('drill.trigger.schedule') : run.startedBy}</dd>
          <dt>{t('drill.col.target')}</dt>
          <dd>{run.targetSourceName}</dd>
          <dt>{t('drill.field.check')}</dt>
          <dd>{run.check ? (report.checkName ?? t('drill.field.checkGeneric')) : t('drill.check.off')}</dd>
          <dt>{t('sheet.printed')}</dt>
          <dd>{formatUtc(printedUtc)}</dd>
        </dl>
        <table class="sheet-rows">
          <thead>
            <tr>
              <th>{t('drill.col.database')}</th>
              <th>{t('drill.col.outcome')}</th>
              <th>{t('drill.col.point')}</th>
              <th>{t('drill.col.age')}</th>
              <th>{t('drill.col.total')}</th>
              <th>{t('drill.col.check')}</th>
              <th>{t('drill.col.cleanup')}</th>
            </tr>
          </thead>
          <tbody>
            {#each report.items as item (item.database)}
              <tr>
                <td>{item.database}</td>
                <td>{t(`drill.item.${item.outcome}`)}{#if item.error != null}: {item.error.code}{/if}</td>
                <td>{item.restoredPointUtc == null ? t('drill.none') : formatUtc(item.restoredPointUtc)}</td>
                <td>{age(item.pointAgeSeconds)}</td>
                <td>{duration(item.totalMs)}</td>
                <td>{checkText(item)}</td>
                <td>{cleanup(item)}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      </section>
    {/if}
  </section>
</div>
