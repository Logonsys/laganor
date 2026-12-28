<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import { failedOf, runningOf, type OutcomeOf } from '../../lib/actionResult';
  import { checkSummaryOutcome } from '../../lib/operationOutcome';
  import type { PreflightCheck } from '../../lib/api/types';
  import { formatUtcTime } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import { isAcknowledged, needsAcknowledgement } from '../../lib/sourceForm';
  import { checkVerdict, orderedChecks } from '../../lib/checkVerdict';
  import CheckTable from '../CheckTable.svelte';
  import CheckVerdictBar from '../CheckVerdictBar.svelte';
  import FixPanel from './FixPanel.svelte';

  interface Props {
    source: SourceDraftState;
    canAdminister: boolean;
    editing?: boolean;
    onsave: (enable: boolean) => Promise<void>;
  }

  let { source, canAdminister, editing = false, onsave }: Props = $props();

  const sourceEnabled = $derived(source.draft?.sourceEnabled ?? false);
  const canSaveChanges = $derived(!sourceEnabled || source.draft?.canEnable === true);

  const run = $derived(source.draft?.checks ?? null);
  const checks = $derived(source.checks);
  const fixable = $derived(source.fixable);
  const verdict = $derived(checkVerdict(checks, run?.current ?? false, (check) => isAcknowledged(source.draft, check)));
  let showPassed = $state(false);
  let saving = $state<boolean | null>(null);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());

  function failureOf(title: () => string, action: 'checks' | 'save'): OutcomeOf | null {
    const failure = source.failure;
    if (failure !== null && (failure.action === action || failure.action === 'sync')) {
      const error = failure.error;
      return failedOf(title, () => error.title, null, error.code === '' ? null : error.code);
    }
    return source.issues.length > 0 ? failedOf(title, () => t('result.fixFields')) : null;
  }

  async function runChecks(): Promise<void> {
    resultOf = runningOf(() => t('checks.runningTitle'), () => t('checks.runningText'));
    await source.runChecks();
    const failed = failureOf(() => t('checks.notFinishedTitle'), 'checks');
    const latest = source.draft?.checks ?? null;
    if (failed !== null) {
      resultOf = failed;
    } else if (latest !== null) {
      const time = new Date();
      const summary = { errors: latest.failed, warnings: latest.warnings };
      resultOf = () => checkSummaryOutcome(summary, t, time);
    } else {
      resultOf = null;
    }
  }

  async function save(enable: boolean): Promise<void> {
    saving = enable;
    resultOf = null;
    await onsave(enable);
    saving = null;
    resultOf = failureOf(() => t('result.notSaved'), 'save');
  }
  const rows = $derived(showPassed ? [...orderedChecks(verdict), ...verdict.passed] : orderedChecks(verdict));
  const aside = $derived.by(() => {
    if (run === null) {
      return undefined;
    }
    const parts = [t('addSource.checks.runAt', { time: formatUtcTime(run.runUtc) }), i18n.plural('addSource.checks.failed', run.failed), i18n.plural('addSource.checks.warnings', run.warnings)];
    return parts.join(', ') + (run.current ? '' : ` (${t('addSource.checks.outdated')})`);
  });

  function result(check: PreflightCheck): string {
    const base = t(`addSource.checks.status.${check.status}`);
    return needsAcknowledgement(check) && isAcknowledged(source.draft, check) ? t('addSource.checks.acknowledgedResult', { result: base }) : base;
  }
</script>

<section class="box wide" aria-label={t('addSource.checks.label')}>
  <h2>{t('addSource.checks.title')}{#if aside}<span>{aside}</span>{/if}</h2>
  {#if run === null}
    {#if source.busy !== 'checks'}<p class="msg">{t('addSource.checks.notRun')}</p>{/if}
  {:else}
    <CheckVerdictBar {verdict} subject="source" />
    {#if rows.length > 0}
    <CheckTable checks={rows} {result}>
      {#snippet fix(check)}
        {#if check.status === 'error' && fixable !== null && check.kind === fixable.kind}
          <a href="#s-fix">{t('addSource.checks.seeBelow')}</a>
        {:else if check.fix}
          {check.fix}
        {/if}
      {/snippet}
      {#snippet action(check)}
        {#if needsAcknowledgement(check) && run.current}
          {#if isAcknowledged(source.draft, check)}
            <span class="hint">{t('addSource.checks.acknowledged')}</span>
          {:else}
            <div class="tb"><button type="button" disabled={source.busy !== null || !canAdminister} onclick={() => void source.acknowledge(check)} aria-label={t('addSource.checks.acknowledgeOne', { check: check.name })}>{t('addSource.checks.acknowledge')}</button></div>
          {/if}
        {/if}
      {/snippet}
    </CheckTable>
    {/if}
    {#if verdict.passed.length > 0}
      <div class="tb pad sep"><button type="button" class="linkish" aria-expanded={showPassed} onclick={() => (showPassed = !showPassed)}>{showPassed ? t('checks.passed.hide') : i18n.plural('checks.passed.show', verdict.passed.length)}</button></div>
    {/if}
  {/if}
  {#if fixable !== null}
    <FixPanel {source} check={fixable} {canAdminister} />
  {/if}
  {#if source.failure?.action === 'acknowledge'}
    <p class="msg err sep" role="alert">{source.failure.error.title}{#if source.failure.error.code}<span class="code mono">{source.failure.error.code}</span>{/if}</p>
  {/if}
  <div class="tb pad sep">
    <button type="button" disabled={source.busy !== null || source.form.engine === ''} onclick={() => void runChecks()}>{source.busy === 'checks' ? t('source.checksRunning') : run === null ? t('addSource.checks.run') : t('addSource.checks.runAgain')}</button>
    {#if editing}
      <button type="button" class={{ pri: canSaveChanges }} disabled={source.busy !== null || !canSaveChanges} aria-describedby="s-enable-hint" onclick={() => void save(false)}>{saving !== null ? t('busy.saving') : t('editSource.save')}</button>
      <span class="hint inline" id="s-enable-hint">{sourceEnabled ? t('editSource.saveHintEnabled') : t('editSource.saveHintDisabled')}</span>
    {:else}
      <button type="button" disabled={source.busy !== null || source.form.engine === ''} onclick={() => void save(false)}>{saving === false ? t('busy.saving') : t('addSource.checks.saveDisabled')}</button>
      <button type="button" class={{ pri: source.draft?.canEnable === true }} disabled={source.busy !== null || source.draft?.canEnable !== true} aria-describedby="s-enable-hint" onclick={() => void save(true)}>{saving === true ? t('busy.saving') : t('addSource.checks.saveEnabled')}</button>
      <span class="hint inline" id="s-enable-hint">{t('addSource.checks.enableHint')}</span>
    {/if}
  </div>
  <ActionResult {outcome} />
</section>
