<script lang="ts">
  import { onMount } from 'svelte';
  import { formatUtcTime } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { checkVerdict, orderedChecks } from '../../lib/checkVerdict';
  import CheckTable from '../CheckTable.svelte';
  import CheckVerdictBar from '../CheckVerdictBar.svelte';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  const run = $derived(target.draft?.checks ?? null);
  const pending = $derived(target.pendingWarnings);
  const verdict = $derived(checkVerdict(target.checks, run?.current ?? false, () => target.draft?.acknowledged === true));
  let showPassed = $state(false);
  const rows = $derived(showPassed ? [...orderedChecks(verdict), ...verdict.passed] : orderedChecks(verdict));

  onMount(() => {
    if ((run === null || !run.current) && target.busy === null && target.form.kind !== '') {
      void target.runChecks();
    }
  });
</script>

<section class="box wide" aria-label={t('addTarget.checks.label')}>
  {#if target.busy === 'checks'}
    <p class="msg" role="status">{t('addSource.checks.running')}</p>
  {:else if target.failure?.action === 'checks'}
    <p class="msg err" role="alert">{target.failure.error.title}{#if target.failure.error.code}<span class="code mono">{target.failure.error.code}</span>{/if}</p>
  {/if}
  {#if run !== null && target.busy !== 'checks'}
    <CheckVerdictBar {verdict} subject="target" />
    {#if rows.length > 0}<CheckTable checks={rows} />{/if}
    <div class="tb pad check-links">
      {#if verdict.passed.length > 0}
        <button type="button" class="linkish" aria-expanded={showPassed} onclick={() => (showPassed = !showPassed)}>{showPassed ? t('checks.passed.hide') : i18n.plural('checks.passed.show', verdict.passed.length)}</button>
      {/if}
      <button type="button" class="linkish" disabled={target.busy !== null} onclick={() => void target.runChecks()}>{t('addTarget.checks.again')}</button>
      <span class="hint inline">{t('addSource.checks.runAt', { time: formatUtcTime(run.runUtc) })}{run.current ? '' : ` (${t('addSource.checks.outdated')})`}</span>
    </div>
  {/if}
  {#if pending.length > 0 && target.busy !== 'checks'}
    <div class="swl sep">
      <label><span>{t('addTarget.checks.acknowledge')}</span><input type="checkbox" role="switch" class="sw" checked={target.draft?.acknowledged === true} disabled={target.busy !== null} onchange={(event) => void target.acknowledge(event.currentTarget.checked)} /></label>
    </div>
  {/if}
  {#if target.failure?.action === 'save' || target.failure?.action === 'acknowledge'}
    <p class="msg err sep" role="alert">{target.failure.error.title}{#if target.failure.error.code}<span class="code mono">{target.failure.error.code}</span>{/if}</p>
  {/if}
</section>
