<script lang="ts">
  import { tick } from 'svelte';
  import ActionResult from '../ActionResult.svelte';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import RichText from '../RichText.svelte';
  import { api, session } from '../../lib/app.svelte';
  import type { Operation } from '../../lib/api/types';
  import type { ShellData } from '../../lib/data.svelte';
  import { errorOutcome } from '../../lib/errors';
  import { formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { allows } from '../../lib/permissions';
  import { progressText } from '../../lib/progress.svelte';
  import { conditionKey, outcomeTone, readRunResult } from '../../lib/restore';
  import type { RestorePageState } from '../../lib/restorePage.svelte';
  import { hrefFor } from '../../lib/router.svelte';

  interface Props {
    page: RestorePageState;
    operation: Operation | null;
    data: ShellData;
  }

  let { page, operation, data }: Props = $props();

  let confirming = $state(false);
  let cancelling = $state(false);
  let cancelOf = $state<OutcomeOf | null>(null);
  const cancelOutcome = $derived(cancelOf === null ? null : cancelOf());
  let finishedBlock = $state<HTMLElement | null>(null);
  const progress = $derived(operation === null ? undefined : data.progress.progress.get(operation.id));
  const result = $derived(readRunResult(operation));
  const evaluation = $derived(page.evaluation);
  const server = $derived(evaluation?.targetServer ?? '');
  const database = $derived(evaluation?.targetDatabase ?? page.form.newName);
  const running = $derived(operation === null || operation.state === 'running');
  const outcome = $derived(result?.outcome ?? (operation?.state === 'cancelled' ? 'cancelled' : operation?.state === 'failed' ? 'failed' : 'succeeded'));
  const canCancel = $derived(allows(session.role, 'operate'));
  const outcomeTitle = $derived(
    outcome === 'cancelled' ? t('result.cancelled') : outcome === 'failed' ? t('result.failed') : outcome === 'completed-with-errors' ? t('result.partial') : t('result.done')
  );

  $effect(() => {
    if (!running) {
      void tick().then(() => finishedBlock?.focus());
    }
  });

  async function cancel(): Promise<void> {
    cancelOf = null;
    if (operation === null) {
      confirming = false;
      return;
    }
    cancelling = true;
    try {
      await api.post(`/operations/${encodeURIComponent(operation.id)}/cancel`);
      cancelOf = doneOf(() => t('result.cancelRequested'), () => t('restore.status.cancelDone'));
    } catch (error) {
      cancelOf = errorOutcome(() => t('result.notCancelled'), error, t);
    } finally {
      cancelling = false;
      confirming = false;
    }
    await data.loadOperations();
  }

  function outcomeText(): string {
    if (outcome === 'cancelled') {
      return t('restore.result.cancelled');
    }
    if (outcome === 'failed') {
      const phase = result?.failedPhase ?? null;
      const reason = operation?.errorMessage ?? '';
      return phase === null ? t('restore.result.failed', { reason }) : t('restore.result.failedAt', { phase: t(`restore.phaseName.${phase}`), step: result?.failedStep ?? 1, reason });
    }
    if (outcome === 'completed-with-errors') {
      return t('restore.result.partial', { reason: operation?.errorMessage ?? '' });
    }
    return result?.drill ? t('restore.result.drillPassed') : t('restore.result.succeeded');
  }
</script>

<div class="confirm-bar restore-status" role="status" aria-live="polite">
  {#if running}
    <div class="stack">
      <strong><RichText template={t(page.form.drill ? 'restore.status.runningDrill' : page.form.mode === 'replace' ? 'restore.status.runningReplace' : 'restore.status.running')} mono={{ source: page.form.database, database }} plain={{ server }} /></strong>
      <span class="row nowrap">
        {#if progress?.percent != null}<span class="pg" role="progressbar" aria-label={t('restore.status.progressLabel')} aria-valuemin="0" aria-valuemax="100" aria-valuenow={progress.percent}><b style:width="{progress.percent}%"></b></span>{/if}
        <span class="tx-run">{progressText('restore', progress, t)}{#if operation?.cancelRequested}, {t('operation.cancelRequested')}{/if}</span>
      </span>
      <span class="sub">{t('restore.status.where')}</span>
    </div>
    {#if canCancel && operation !== null && !operation.cancelRequested}
      <div class="tb">
        {#if confirming}
          <span class="dconfirm-text">{t('restore.status.cancelQuestion')}</span>
          <button type="button" class="pri" disabled={cancelling} onclick={() => void cancel()}>{cancelling ? t('busy.cancelling') : t('restore.status.cancelConfirm')}</button>
          <button type="button" disabled={cancelling} onclick={() => (confirming = false)}>{t('restore.status.cancelKeep')}</button>
        {:else}
          <button type="button" onclick={() => { confirming = true; cancelOf = null; }}>{t('restore.status.cancel')}</button>
        {/if}
      </div>
    {/if}
    {#if cancelOutcome !== null}<div class="restore-cancel-result"><ActionResult outcome={cancelOutcome} tasks={false} /></div>{/if}
  {:else}
    <div class="stack restore-finished" tabindex="-1" bind:this={finishedBlock}>
      <strong class="tx-{outcomeTone(outcome)}">{outcomeTitle}</strong>
      <span>{outcomeText()}</span>
      {#if result !== null}
        <span><RichText template={t(conditionKey(result.condition), {})} mono={{ database: result.targetDatabase, source: result.database, time: formatUtc(result.pointUtc) }} plain={{ server }} /></span>
        {#if result.checkOutcome === 'passed'}<span>{t('restore.result.checkPassed')}</span>{:else if result.checkOutcome === 'failed'}<span class="tx-bad">{i18n.plural('restore.result.checkFailed', result.checkErrors ?? 0)}</span>{:else if result.checkOutcome === 'not-run'}<span class="tx-warn">{t('restore.result.checkNotRun')}</span>{/if}
        <span class="sub">{result.serverRead === true ? t('restore.result.serverRead') : result.stagingRemoved ? t('restore.result.stagingRemoved') : t('restore.result.stagingLeft')}</span>
      {/if}
    </div>
    <div class="tb">
      <a class="button-link" href={hrefFor({ name: 'source', id: page.sourceId, tab: 'backups' })}>{t('restore.result.showRestores')}</a>
      <button type="button" onclick={() => page.restart()}>{t('restore.result.again')}</button>
    </div>
  {/if}
</div>
