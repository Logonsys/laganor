<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import CheckTable from '../CheckTable.svelte';
  import StateMessage from '../StateMessage.svelte';
  import type { PreflightCheck } from '../../lib/api/types';
  import { formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';

  interface Props {
    page: SourcePageState;
    canOperate: boolean;
    canAdminister: boolean;
  }

  let { page, canOperate, canAdminister }: Props = $props();

  const value = $derived(page.checks.data);
  const result = $derived(value?.result ?? null);
  const summary = $derived(value?.summary ?? null);
  const checkOutcome = $derived(page.checkFrom === 'tab' && page.checkOf !== null ? page.checkOf() : null);
  const ackOutcome = $derived(page.acknowledged === null ? null : page.acknowledged.outcomeOf());

  function needsAcknowledgement(check: PreflightCheck): boolean {
    return (check.status === 'warning' || check.status === 'skipped') && check.acknowledgeable !== false;
  }

  function acknowledgement(check: PreflightCheck) {
    return value?.acknowledgements.find((entry) => entry.kind === check.kind && entry.finding === check.finding) ?? null;
  }

  function resultText(check: PreflightCheck): string {
    const base = t(`addSource.checks.status.${check.status}`);
    return needsAcknowledgement(check) && acknowledgement(check) !== null ? t('addSource.checks.acknowledgedResult', { result: base }) : base;
  }
</script>

<div class="content">
  <section class="box wide" aria-label={t('addSource.checks.label')}>
    <h2>
      {t('addSource.checks.title')}
      {#if summary !== null}<span>{t('checks.aside', { time: formatUtc(summary.runUtc), name: value?.startedBy ?? '' })}, {i18n.plural('addSource.checks.failed', summary.errors)}, {i18n.plural('addSource.checks.warnings', summary.warnings)}</span>{/if}
    </h2>
    {#if value === null}
      <StateMessage status={page.checks.status} error={page.checks.error} />
    {:else if result === null}
      {#if !page.checking}<p class="msg">{t('checks.notRun')}</p>{/if}
    {:else}
      <CheckTable checks={result.checks} result={resultText}>
        {#snippet action(check)}
          {#if needsAcknowledgement(check)}
            {const done = $derived(acknowledgement(check))}
            {const key = $derived(`${check.kind}|${check.finding}`)}
            {#if done !== null}
              <span class="hint">{t('checks.acknowledgedBy', { name: done.acknowledgedBy })}</span>
            {:else if canAdminister}
              <div class="tb"><button type="button" disabled={page.checking || page.acknowledging !== null} onclick={() => void page.acknowledge(check.kind, check.finding, check.name)} aria-label={t('addSource.checks.acknowledgeOne', { check: check.name })}>{page.acknowledging === key ? t('busy.acknowledging') : t('addSource.checks.acknowledge')}</button></div>
            {/if}
            {#if page.acknowledged?.key === key}<ActionResult outcome={ackOutcome} tasks={false} />{/if}
          {/if}
        {/snippet}
      </CheckTable>
    {/if}
    {#if canOperate}
      <div class="tb pad sep">
        <button type="button" disabled={page.checking} onclick={() => void page.runChecks('tab')}>{page.checking ? t('source.checksRunning') : result === null ? t('addSource.checks.run') : t('addSource.checks.runAgain')}</button>
      </div>
      <ActionResult outcome={checkOutcome} />
    {/if}
  </section>
</div>
