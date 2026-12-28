<script lang="ts">
  import { tick } from 'svelte';
  import ActionResult from '../../ActionResult.svelte';
  import StateMessage from '../../StateMessage.svelte';
  import { useShell } from '../../../lib/context';
  import { formatBytes } from '../../../lib/format';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import {
    bestCovered,
    formSchedule,
    isDraftDirty,
    isFirstUse,
    jobResult,
    kindName,
    offsetText,
    pauseDefault,
    quantity,
    rowTint,
    scheduleText,
    unitsInScope,
    worstLoss,
    missedStartText,
    zonedShort,
    zonedToUtc,
    zonedWithDay,
    type JobDraft,
    type JobKind,
    type TextKit
  } from '../../../lib/jobs';
  import type { JobsPageState } from '../../../lib/jobsPage.svelte';
  import { engineName } from '../../../lib/names';
  import type { SourcePageState } from '../../../lib/sourcePage.svelte';

  interface Props {
    jobs: JobsPageState;
    page: SourcePageState;
    canAdminister: boolean;
  }

  let { jobs, page, canAdminister }: Props = $props();

  const data = useShell();
  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const list = $derived(jobs.list.data);
  const zone = $derived(jobs.zone);
  const units = $derived(jobs.options.data?.units ?? null);
  const targetNames = $derived(new Map((jobs.options.data?.targets ?? []).map((target) => [target.id, target.name])));
  const scheduler = $derived(data.system.data?.scheduler ?? null);
  let confirmDelete = $state<string | null>(null);
  let pausing = $state(false);
  let pauseDate = $state('');
  let pauseTime = $state('');
  let pauseProblem = $state<string | null>(null);

  function storedIn(draft: JobDraft, index: number): string {
    const keep = jobs.plan?.keep[index];
    if (keep !== undefined && jobs.plan?.keep.length === jobs.drafts.length) {
      return keep.targets.filter((target) => target.writeHere).map((target) => target.targetName).join(', ');
    }
    if (draft.form.targets !== null) {
      return draft.form.targets.filter((target) => target.enabled).map((target) => targetNames.get(target.targetId) ?? target.targetId).join(', ');
    }
    return (draft.live?.storedIn ?? []).map((target) => target.name).join(', ');
  }

  function databases(draft: JobDraft): string {
    if (units !== null && units.length > 0) {
      return i18n.number(unitsInScope(draft.form, units).length);
    }
    return draft.live?.databaseCount != null ? i18n.number(draft.live.databaseCount) : '';
  }

  function percentFor(draft: JobDraft): number | null {
    const id = draft.live?.runningOperationId ?? null;
    return id === null ? null : (data.progress.progress.get(id)?.percent ?? null);
  }

  function nextRun(draft: JobDraft): { text: string; mono: boolean } {
    if (draft.base === null) {
      return { text: t('jobs.next.afterSave'), mono: false };
    }
    const next = draft.live?.nextRunUtc ?? null;
    if (next !== null) {
      return { text: zonedShort(next, zone), mono: true };
    }
    if (!draft.form.enabled) {
      return { text: t('jobs.next.disabled'), mono: false };
    }
    return { text: t('jobs.next.none'), mono: false };
  }

  function nextKind(): JobKind {
    const present = jobs.drafts.map((draft) => draft.form.kind);
    if (!present.includes('full')) {
      return 'full';
    }
    for (const kind of ['log', 'differential'] as JobKind[]) {
      if (jobs.kinds.includes(kind) && !present.includes(kind)) {
        return kind;
      }
    }
    return 'full';
  }

  async function add(kind: JobKind): Promise<void> {
    jobs.addJob(kind);
    await tick();
    document.getElementById('j-name')?.focus();
  }

  async function remove(key: string): Promise<void> {
    const removed = await jobs.remove(key);
    confirmDelete = null;
    if (removed) {
      await page.loadSource();
    }
  }

  function openPause(): void {
    const value = pauseDefault(new Date(), zone);
    pauseDate = value.date;
    pauseTime = value.time;
    pauseProblem = null;
    pausing = true;
  }

  async function pause(): Promise<void> {
    const until = zonedToUtc(pauseDate, pauseTime, zone);
    if (until === null) {
      pauseProblem = t('jobs.pause.invalid');
      return;
    }
    if (until.getTime() <= Date.now()) {
      pauseProblem = t('jobs.pause.past');
      return;
    }
    pauseProblem = null;
    if (await jobs.pause(until, () => `${zonedWithDay(until.toISOString(), zone, kit)} (${zone})`)) {
      pausing = false;
    }
  }

  const deleting = $derived(confirmDelete === null ? null : (jobs.drafts.find((draft) => draft.key === confirmDelete) ?? null));
  const orphaned = $derived(
    deleting !== null && deleting.form.kind === 'full' && jobs.drafts.filter((draft) => draft.form.kind === 'full').length === 1
      ? jobs.drafts.filter((draft) => draft.form.kind !== 'full').map((draft) => draft.form.name)
      : []
  );
  const hint = $derived(jobs.hint);
  const actionOutcome = $derived(jobs.actionResult === null ? null : jobs.actionResult.outcomeOf());
  const engine = $derived(engineName(jobs.options.data?.engine ?? '', data.engines.data));
</script>

<section class="box wide" aria-label={t('jobs.title')}>
  <h2>{t('jobs.title')}{#if list !== null}<span>{t('jobs.zone', { zone: list.timeZone, offset: offsetText(list.utcOffsetMinutes) })}</span>{/if}</h2>
  {#if list === null}
    <StateMessage status={jobs.list.status} error={jobs.list.error} />
  {:else}
    <table class="jobs">
      <thead>
        <tr>
          <th scope="col">{t('jobs.col.job')}</th>
          <th scope="col">{t('jobs.col.type')}</th>
          <th scope="col">{t('jobs.col.runs')}</th>
          <th scope="col" class="num">{t('jobs.col.databases')}</th>
          <th scope="col">{t('jobs.col.storedIn')}</th>
          <th scope="col">{t('jobs.col.lastRun')}</th>
          <th scope="col">{t('jobs.col.result')}</th>
          <th scope="col">{t('jobs.col.nextRun')}</th>
          <th scope="col" class="num">{t('jobs.col.enabled')}</th>
        </tr>
      </thead>
      <tbody>
        {#each jobs.drafts as draft, index (draft.key)}
          {const selected = $derived(jobs.selected?.key === draft.key)}
          {const live = $derived(draft.live)}
          {const result = $derived(live === null ? null : jobResult(live, percentFor(draft), kit))}
          {const next = $derived(nextRun(draft))}
          <tr class={[`tint-${rowTint(live)}`, { sel: selected }]}>
            <th scope="row">
              <button type="button" class="linkish" aria-pressed={selected} onclick={() => jobs.select(draft.key)}>{draft.form.name.trim() === '' ? t('jobs.unnamed') : draft.form.name}</button>
              {#if draft.base === null}<span class="flag tx-warn">{t('jobs.state.new')}</span>{:else if isDraftDirty(draft)}<span class="flag tx-warn">{t('jobs.state.changed')}</span>{/if}
            </th>
            <td>{kindName(draft.form.kind, kit)}</td>
            <td class="wrap runs">{scheduleText(formSchedule(draft.form), kit)}</td>
            <td class="num">{databases(draft)}</td>
            <td class="wrap stored">{storedIn(draft, index)}</td>
            <td>
              {#if live?.lastRun}
                <span class="mono">{zonedShort(live.lastRun.startedUtc, zone)}</span>{#if live.lastRun.durationMilliseconds != null}<span class="sub block">{quantity(live.lastRun.durationMilliseconds / 1000, kit)}</span>{/if}
              {:else}
                <span class="sub">{t('jobs.lastRun.never')}</span>
              {/if}
            </td>
            <td class="wrap result">
              {#if result === null}
                <span class="sub">{t('jobs.result.unsaved')}</span>
              {:else}
                <span class={[`tx-${result.tone}`, { strong: result.tone === 'bad' || result.tone === 'warn' }]}>{result.text}</span>
                {#if live?.lastRun && (live.lastRun.fullInstead ?? 0) > 0}<span class="sub block tx-warn">{i18n.plural('jobs.result.fullInstead', live.lastRun.total, { failed: live.lastRun.fullInstead ?? 0, reason: live.lastRun.chainReason?.message ?? '' })}</span>{/if}
                {#if live?.alert}<span class="sub block tx-warn">{live.alert.message}</span>{/if}
                {#if live?.missedStart}<span class="sub block tx-warn">{missedStartText(live.missedStart, zone, kit)}</span>{/if}
              {/if}
            </td>
            <td>{#if next.mono}<span class="mono">{next.text}</span>{:else}<span class="sub">{next.text}</span>{/if}</td>
            <td class="num">
              <input
                type="checkbox"
                role="switch"
                class="sw"
                aria-label={t('jobs.enableAria', { name: draft.form.name })}
                checked={draft.form.enabled}
                disabled={!canAdminister}
                onchange={(event) => void jobs.setEnabled(draft.key, event.currentTarget.checked)} />
            </td>
          </tr>
          {#if jobs.actionResult?.at === draft.key}<tr class="row-result"><td colspan="9"><ActionResult outcome={actionOutcome} tasks={false} /></td></tr>{/if}
        {/each}
      </tbody>
    </table>
    {#if jobs.drafts.length === 0}<p class="msg">{t('jobs.none')}</p>{/if}

    {#if jobs.pausedUntilUtc !== null}
      <p class="msg sep tx-warn strong" role="status">
        {t('jobs.pause.paused')}{' '}<span class="mono">{zonedWithDay(jobs.pausedUntilUtc, zone, kit)}</span>{' '}{t('jobs.pause.pausedZone', { zone })}
        <span class="sub block">{t('jobs.pause.manual')}</span>
      </p>
    {/if}
    {#if scheduler !== null && !scheduler.scheduleEnabled}
      <p class="msg sep tx-warn">{t('jobs.schedulerOff')}</p>
    {/if}

    {#if canAdminister}
      <div class="tb pad sep">
        <button type="button" onclick={() => void add(nextKind())}>{t('jobs.add')}</button>
        <button type="button" disabled={jobs.selected === null} onclick={() => { if (jobs.selected !== null) { jobs.duplicate(jobs.selected.key); } }}>{t('jobs.duplicate')}</button>
        <button type="button" disabled={jobs.selected === null || jobs.busy} onclick={() => { confirmDelete = jobs.selected?.key ?? null; jobs.actionResult = null; }}>{t('jobs.delete')}</button>
        {#if jobs.pausedUntilUtc !== null}
          <button type="button" disabled={jobs.busy} onclick={() => void jobs.resume()}>{jobs.busyAction === 'resume' ? t('jobs.pause.resuming') : t('jobs.pause.resume')}</button>
        {:else}
          <button type="button" aria-expanded={pausing} onclick={() => { jobs.actionResult = null; if (pausing) { pausing = false; } else { openPause(); } }}>{t('jobs.pause.button')}</button>
        {/if}
      </div>
    {/if}

    {#if deleting !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="jobs-delete-title">
        <div class="stack">
          <strong id="jobs-delete-title">{deleting.base === null ? t('jobs.delete.questionNew', { name: deleting.form.name }) : t('jobs.delete.question', { name: deleting.form.name })}</strong>
          {#if deleting.base !== null}<span>{t('jobs.delete.keeps')}</span>{/if}
          {#if orphaned.length > 0}<span class="tx-warn">{t('jobs.delete.orphans', { names: orphaned.join(', ') })}</span>{/if}
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={jobs.busy} onclick={() => void remove(deleting.key)}>{jobs.busyAction === 'delete' ? t('busy.deleting') : t('jobs.delete.confirm')}</button>
          <button type="button" disabled={jobs.busy} onclick={() => (confirmDelete = null)}>{t('jobs.delete.keep')}</button>
        </div>
      </div>
    {/if}
    {#if jobs.actionResult?.at === 'row'}<ActionResult outcome={actionOutcome} tasks={false} />{/if}

    {#if pausing && jobs.pausedUntilUtc === null}
      <div class="f sep" role="group" aria-labelledby="j-pause-label">
        <label id="j-pause-label" for="j-pause-date">{t('jobs.pause.until')}</label>
        <div class="stack">
          <div class="row nowrap">
            <input id="j-pause-date" type="date" class="mono" value={pauseDate} aria-invalid={pauseProblem !== null} oninput={(event) => (pauseDate = event.currentTarget.value)} />
            <input id="j-pause-time" type="text" class="mono num" value={pauseTime} aria-label={t('jobs.pause.time')} aria-invalid={pauseProblem !== null} oninput={(event) => (pauseTime = event.currentTarget.value)} />
          </div>
          <span class="hint">{t('jobs.pause.hint', { zone })}</span>
        </div>
        {#if pauseProblem !== null}<p class="error" role="alert">{pauseProblem}</p>{/if}
        <span></span>
        <div class="tb">
          <button type="button" class="pri" disabled={jobs.busy} onclick={() => void pause()}>{jobs.busyAction === 'pause' ? t('jobs.pause.pausing') : t('jobs.pause.confirm')}</button>
          <button type="button" disabled={jobs.busy} onclick={() => (pausing = false)}>{t('jobs.pause.cancel')}</button>
        </div>
      </div>
      {#if jobs.actionResult?.at === 'pause'}<ActionResult outcome={actionOutcome} tasks={false} />{/if}
    {/if}

    {#if hint !== null && isFirstUse(list.jobs)}
      {const now = $derived(worstLoss(hint.current.give))}
      {const log = $derived(hint.log === null ? null : bestCovered(hint.log.give, 'log'))}
      {const differential = $derived(hint.differential === null ? null : bestCovered(hint.differential.give, 'differential'))}
      {const total = $derived(hint.current.give.databases.length)}
      <div class="msg sep firstuse">
        <p>
          {t('jobs.first.what')}
          {now === null ? t('jobs.first.nowUnknown') : t('jobs.first.now', { loss: quantity(now, kit) })}
        </p>
        {#if !jobs.kinds.includes('log') && !jobs.kinds.includes('differential')}
          <p>{t('jobs.first.fullOnly', { engine })}</p>
        {:else if log === null && differential === null}
          <p>{t('jobs.first.unknown')}</p>
          {#if canAdminister}
            <div class="tb">
              {#if jobs.kinds.includes('log')}<button type="button" onclick={() => void add('log')}>{t('jobs.first.addLog')}</button>{/if}
              {#if jobs.kinds.includes('differential')}<button type="button" onclick={() => void add('differential')}>{t('jobs.first.addDifferential')}</button>{/if}
            </div>
          {/if}
        {:else}
          <p>
            {#if log !== null && hint.log !== null}{t('jobs.first.log', { loss: quantity(log.loss, kit), count: i18n.number(log.count), total: i18n.number(total), upload: formatBytes(Math.max(0, hint.log.give.uploadBytesPerWeek - hint.current.give.uploadBytesPerWeek), i18n.language) })}{/if}
            {#if differential !== null && hint.differential !== null}{' '}{t('jobs.first.differential', { loss: quantity(differential.loss, kit), upload: formatBytes(Math.max(0, hint.differential.give.uploadBytesPerWeek - hint.current.give.uploadBytesPerWeek), i18n.language) })}{/if}
          </p>
          {#if canAdminister}
            <div class="tb">
              {#if log !== null}<button type="button" onclick={() => void add('log')}>{t('jobs.first.addLog')}</button>{/if}
              {#if differential !== null}<button type="button" onclick={() => void add('differential')}>{t('jobs.first.addDifferential')}</button>{/if}
            </div>
          {/if}
        {/if}
      </div>
    {/if}
  {/if}
</section>
