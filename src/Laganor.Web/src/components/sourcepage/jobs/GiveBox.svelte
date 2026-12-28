<script lang="ts">
  import ActionResult from '../../ActionResult.svelte';
  import OperationResult from '../../OperationResult.svelte';
  import { doneOf, failedOf } from '../../../lib/actionResult';
  import { useShell } from '../../../lib/context';
  import { backupOutcome } from '../../../lib/operationOutcome';
  import { formatBytes } from '../../../lib/format';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import { isDraftDirty, listText, lossText, outsideGroups, quantity, restoreText, sameObjective, type TextKit } from '../../../lib/jobs';
  import type { JobsPageState } from '../../../lib/jobsPage.svelte';
  import { hrefFor, paths } from '../../../lib/router.svelte';
  import type { SourcePageState } from '../../../lib/sourcePage.svelte';

  interface Props {
    jobs: JobsPageState;
    page: SourcePageState;
    canOperate: boolean;
    canAdminister: boolean;
    onsaved: () => void;
  }

  let { jobs, page, canOperate, canAdminister, onsaved }: Props = $props();

  const data = useShell();
  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const give = $derived(jobs.plan?.give ?? null);
  const kinds = $derived(jobs.kinds);
  const enabledCount = $derived(jobs.drafts.filter((draft) => draft.form.enabled).length);
  let editingObjective = $state(false);
  let confirmDiscard = $state(false);
  const selected = $derived(jobs.selected);
  const notice = $derived(page.notice !== null && page.notice.job !== undefined && page.notice.job.id === selected?.base?.id ? page.notice : null);
  const started = $derived(page.startedJob !== null && page.startedOperationId !== null ? (data.operations.data?.items.find((operation) => operation.id === page.startedOperationId) ?? null) : null);
  const objectiveChanged = $derived(!sameObjective(jobs.objectiveForm, jobs.objectiveBase));
  const lossIssue = $derived(jobs.issueText(null, 'objective.maxDataLossMinutes'));
  const downtimeIssue = $derived(jobs.issueText(null, 'objective.maxDowntimeMinutes'));
  const saveOutcome = $derived.by(() => {
    const error = jobs.saveError;
    if (error !== null) {
      return failedOf(() => t('result.notSaved'), () => error.title, null, error.code === '' ? null : error.code)();
    }
    return jobs.savedNotice ? doneOf(() => t('result.saved'), () => t('jobs.save.saved'))() : null;
  });
  const runFailure = $derived(notice !== null && notice.kind === 'error' ? failedOf(() => t('backup.notStarted'), () => notice.error.title, null, notice.error.code === '' ? null : notice.error.code)() : null);

  const pending = $derived.by(() => {
    const items: string[] = [];
    for (const draft of jobs.drafts) {
      if (draft.base === null) {
        items.push(t('jobs.pending.new', { name: draft.form.name }));
      } else if (isDraftDirty(draft)) {
        items.push(t('jobs.pending.changed', { name: draft.form.name }));
      }
    }
    if (JSON.stringify(jobs.windowForm) !== JSON.stringify(jobs.windowBase)) {
      items.push(t('jobs.pending.window'));
    }
    if (objectiveChanged) {
      items.push(t('jobs.pending.objective'));
    }
    return items;
  });

  function objectiveText(): string {
    const objective = give?.objective ?? null;
    const loss = objective?.maxDataLossMinutes ?? null;
    const downtime = objective?.maxDowntimeMinutes ?? null;
    if (loss !== null && downtime !== null) {
      return t('jobs.give.objectiveBoth', { loss: quantity(loss * 60, kit), downtime: quantity(downtime * 60, kit) });
    }
    if (loss !== null) {
      return t('jobs.give.objectiveLoss', { loss: quantity(loss * 60, kit) });
    }
    if (downtime !== null) {
      return t('jobs.give.objectiveDowntime', { downtime: quantity(downtime * 60, kit) });
    }
    return t('jobs.give.objectiveNone');
  }

  async function save(): Promise<void> {
    confirmDiscard = false;
    if (await jobs.save()) {
      editingObjective = false;
      onsaved();
    }
  }

  async function discard(): Promise<void> {
    confirmDiscard = false;
    editingObjective = false;
    await jobs.discard();
  }

  async function runNow(): Promise<void> {
    const draft = selected;
    if (draft === null || draft.base === null) {
      return;
    }
    page.startedFrom = 'tab';
    await page.backUpNow([], { id: draft.base.id, name: draft.form.name, runningOperationId: draft.live?.runningOperationId ?? null, unsaved: isDraftDirty(draft) });
  }

  function proceed(): void {
    if (notice?.kind === 'confirm') {
      void page.backUpNow(notice.reasons, notice.job);
    }
  }

  function title(): string {
    return jobs.drafts.length === 1 ? t('jobs.give.titleOne') : t('jobs.give.title', { count: i18n.number(jobs.drafts.length) });
  }
</script>

<section class={['box wide', { recalc: jobs.planning }]} aria-label={title()} aria-busy={jobs.planning}>
  <h2>{title()}<span>{jobs.planning ? t('jobs.recalculating') : t('jobs.give.aside')}</span></h2>
  {#if give === null}
    {#if jobs.planError !== null}
      <p class="msg err" role="alert">{jobs.planError.title}{#if jobs.planError.code}<span class="code mono">{jobs.planError.code}</span>{/if}</p>
    {:else}
      <p class="msg" role="status">{t('state.loading')}</p>
    {/if}
  {:else}
    <dl class="terms calc">
      <dt>{t('jobs.give.objective')}</dt>
      <dd>
        {#if editingObjective}
          <div class="f short inline-form">
            <label for="j-loss">{t('jobs.give.lossLabel')}</label>
            <div class="stack">
              <div class="row nowrap">
                <input id="j-loss" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={jobs.objectiveForm.loss} aria-invalid={lossIssue !== null} oninput={(event) => jobs.setObjective({ ...jobs.objectiveForm, loss: event.currentTarget.value })} />
                <span class="unit">{t('jobs.give.minutesUnit')}</span>
              </div>
              <span class="hint">{t('jobs.give.emptyHint')}</span>
            </div>
            {#if lossIssue !== null}<p class="error">{lossIssue}</p>{/if}
            <label for="j-downtime">{t('jobs.give.downtimeLabel')}</label>
            <div class="stack">
              <div class="row nowrap">
                <input id="j-downtime" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={jobs.objectiveForm.downtime} aria-invalid={downtimeIssue !== null} oninput={(event) => jobs.setObjective({ ...jobs.objectiveForm, downtime: event.currentTarget.value })} />
                <span class="unit">{t('jobs.give.minutesUnit')}</span>
              </div>
              <span class="hint">{t('jobs.give.downtimeHint')}</span>
            </div>
            {#if downtimeIssue !== null}<p class="error">{downtimeIssue}</p>{/if}
          </div>
          <span class="tb below"><button type="button" onclick={() => (editingObjective = false)}>{t('jobs.give.objectiveDone')}</button></span>
        {:else}
          {objectiveText()}
          {#if objectiveChanged}<span class="sub block tx-warn">{t('jobs.give.objectiveUnsaved')}</span>{/if}
          {#if canAdminister}<span class="tb below"><button type="button" onclick={() => (editingObjective = true)}>{give.objective == null ? t('jobs.give.objectiveSet') : t('jobs.give.objectiveChange')}</button></span>{/if}
        {/if}
      </dd>

      <dt>{t('jobs.give.loss')}</dt>
      <dd>
        {#if give.loss.length === 0}
          <span class="sub">{give.unitsLive ? t('jobs.give.noDatabases') : t('jobs.give.unitsUnknown')}</span>
        {:else}
          {#each give.loss as group, index (index)}
            {index > 0 ? '; ' : ''}{group.worstCaseLossSeconds == null ? i18n.plural('jobs.give.lossNone', group.databases.length) : i18n.plural('jobs.give.lossGroup', group.databases.length, { loss: lossText(group.worstCaseLossSeconds, kit) })}
          {/each}
          {#if !give.unitsLive}<span class="sub block">{t('jobs.give.unitsFromCatalog')}</span>{/if}
          <span class="sub block">{t('jobs.give.lossHint')}</span>
        {/if}
      </dd>

      <dt>{t('jobs.give.outside')}</dt>
      <dd>
        {#if give.objective?.maxDataLossMinutes == null}
          <span class="sub">{t('jobs.give.outsideNoObjective')}</span>
        {:else if give.outsideObjective.length === 0}
          {give.loss.length === 0 ? t('jobs.give.noDatabases') : t('jobs.give.outsideNone')}
        {:else}
          {#each outsideGroups(give) as group, index (index)}
            <span class="block tx-warn">{t('jobs.give.outsideGroup', { loss: lossText(group.loss, kit), names: listText(group.databases, i18n.language), reason: group.reason })}</span>
          {/each}
        {/if}
      </dd>

      <dt>{t('jobs.give.restore')}</dt>
      <dd>{#if give.databases.length === 0}<span class="sub">{t('jobs.give.notKnown')}</span>{:else}{restoreText(give.longestRestore, kit)}{/if}</dd>

      <dt>{t('jobs.give.runs')}</dt>
      <dd>
        {#if enabledCount === 0}
          <span class="sub">{t('jobs.give.noEnabled')}</span>
        {:else}
          {listText(
            kinds.map((kind) => t(`jobs.give.runsKind.${kind}`, { count: i18n.number(give.runsPerWeek[kind]) })),
            i18n.language
          )}
        {/if}
      </dd>

      <dt>{t('jobs.give.upload')}</dt>
      <dd>
        {#if give.uploadByJob.length === 0}
          <span class="sub">{t('jobs.give.noEnabled')}</span>
        {:else if give.databases.length === 0 && give.uploadBasis === 'estimate'}
          <span class="sub">{t('jobs.give.notKnown')}</span>
        {:else}
          {const top = $derived([...give.uploadByJob].sort((a, b) => b.bytes - a.bytes)[0])}
          {t('jobs.give.uploadText', { size: formatBytes(give.uploadBytesPerWeek, i18n.language) })}{#if top !== undefined && give.uploadByJob.length > 1 && top.share > 0}{t('jobs.give.uploadShare', { percent: i18n.number(Math.round(top.share * 100)), job: top.jobName })}{/if}
          <span class="sub block">{t(`jobs.give.basis.${give.uploadBasis}`)}</span>
        {/if}
      </dd>
    </dl>
  {/if}

  <div class="tb pad sep">
    {#if canAdminister}
      <button type="button" class="pri" disabled={jobs.saving || pending.length === 0} onclick={() => void save()}>{jobs.saving ? t('jobs.save.saving') : t('jobs.save.button')}</button>
      <button type="button" disabled={jobs.saving || pending.length === 0} onclick={() => (confirmDiscard = true)}>{t('jobs.discard.button')}</button>
    {/if}
    {#if canOperate}
      <button type="button" disabled={selected === null || selected.base === null || page.starting} onclick={() => void runNow()}>{page.starting && page.notice === null && page.startedFrom === 'tab' ? t('busy.starting') : t('jobs.run.button')}</button>
    {/if}
  </div>
  <ActionResult outcome={saveOutcome} tasks={false} />
  <p class="msg sep" role="status">
    {#if pending.length > 0}
      <span class="tx-warn strong">{t('jobs.pending.title')}</span> {pending.join(', ')}
    {:else}
      {t('jobs.pending.none')}
    {/if}
    {#if selected !== null && selected.base === null && canOperate}<span class="sub block">{t('jobs.run.saveFirst')}</span>{/if}
  </p>
  {#if confirmDiscard}
    <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="jobs-discard-title">
      <div class="stack">
        <strong id="jobs-discard-title">{t('jobs.discard.question')}</strong>
        <span>{pending.join(', ')}</span>
      </div>
      <div class="tb">
        <button type="button" class="pri" onclick={() => void discard()}>{t('jobs.discard.confirm')}</button>
        <button type="button" onclick={() => (confirmDiscard = false)}>{t('jobs.discard.keep')}</button>
      </div>
    </div>
  {/if}

  <div id="jobs-run-notice">
    {#if notice !== null}
      {#if notice.kind === 'blocked'}
        <div class="confirm-bar inbox" role="alert">
          <div class="stack">
            <strong>{t('jobs.run.blocked')}</strong>
            {#each notice.blockers as blocker (blocker.key)}<span>{t(blocker.key, blocker.params)}</span>{/each}
          </div>
          <div class="tb">
            {#if notice.blockers.some((blocker) => blocker.key !== 'backup.block.noKey') && canAdminister}<a class="button-link" href={paths.addTarget}>{t('backup.block.addTarget')}</a>{/if}
            <button type="button" onclick={() => (page.notice = null)}>{t('backup.close')}</button>
          </div>
        </div>
      {:else if notice.kind === 'confirm'}
        <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="jobs-run-title">
          <div class="stack">
            <strong id="jobs-run-title">{t('jobs.run.confirmTitle', { name: notice.job?.name ?? '' })}</strong>
            {#each notice.reasons as reason (reason)}<span>{t(`backup.confirm.${reason}`)}</span>{/each}
          </div>
          <div class="tb">
            <button type="button" class="pri" disabled={page.starting} onclick={proceed}>{page.starting ? t('busy.starting') : notice.reasons.includes('jobRunning') ? t('backup.confirm.restart') : t('jobs.run.anyway')}</button>
            <button type="button" onclick={() => (page.notice = null)}>{notice.reasons.includes('jobRunning') ? t('backup.confirm.keepRunning') : t('jobs.run.dont')}</button>
          </div>
        </div>
      {:else}
        <ActionResult outcome={runFailure} tasks={false} />
      {/if}
    {:else if started !== null && page.startedJob !== null}
      {const name = $derived(page.startedJob.name)}
      {const runId = $derived(started.runId)}
      <OperationResult operation={started} describe={(operation) => backupOutcome(operation, t, name)}>
        {#snippet finished()}
          <div class="tb pad">
            {#if runId != null}<a class="button-link" href={hrefFor({ name: 'source', id: page.id, tab: 'backups', runId })}>{t('backup.showRun')}</a>{/if}
            <button type="button" onclick={() => { page.startedOperationId = null; page.startedJob = null; }}>{t('backup.close')}</button>
          </div>
        {/snippet}
      </OperationResult>
    {/if}
  </div>
</section>
