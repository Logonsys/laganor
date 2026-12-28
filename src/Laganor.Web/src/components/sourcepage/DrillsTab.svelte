<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import ActionResult from '../ActionResult.svelte';
  import Segmented from '../Segmented.svelte';
  import StateMessage from '../StateMessage.svelte';
  import DrillReportView from './DrillReportView.svelte';
  import type { DayOfWeek, DrillRun, DrillSelection, ScheduleRepeat } from '../../lib/api/types';
  import { drillNotifies, drillSelections, hoursChoices } from '../../lib/drill';
  import { DrillPageState } from '../../lib/drillPage.svelte';
  import { formatDuration, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { cronOf, daysText, longMinutes, type TextKit } from '../../lib/jobs';
  import { hrefFor, router } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';
  import { weekdays } from '../../lib/targetForm';

  interface Props {
    page: SourcePageState;
    runId?: number;
    canOperate: boolean;
    canAdminister: boolean;
  }

  let { page, runId, canOperate, canAdminister }: Props = $props();

  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const drill = new DrillPageState(untrack(() => () => page.id), t, (key, count, params) => i18n.plural(key, count, params));
  let leaving = $state<string | null>(null);
  let leaveBar = $state<HTMLDivElement | null>(null);

  const plan = $derived(drill.plan.data);
  const form = $derived(drill.form);
  const latest = $derived(plan?.latest ?? null);
  const report = $derived(drill.report.data);
  const latestReport = $derived(report !== null && latest !== null && report.run.id === latest.id ? report : null);
  const runs = $derived(drill.runs.data?.items ?? []);
  const repeatChoices = $derived((['on-days', 'cron'] as ScheduleRepeat[]).map((repeat) => ({ value: repeat, label: t(`drill.repeat.${repeat}`) })));
  const selectionChoices = $derived(drillSelections.map((value) => ({ value, label: t(`drill.selection.${value}`) })));
  const notifyChoices = $derived(drillNotifies.map((value) => ({ value, label: t(`drill.notify.${value}`) })));
  const readonly = $derived(!canAdminister);
  const busy = $derived(drill.starting || drill.watching !== null);

  onMount(() => {
    void drill.load();
    return router.guard((href) => {
      if (!drill.dirty) {
        return true;
      }
      if (href !== '') {
        leaving = href;
        void tick().then(() => {
          leaveBar?.scrollIntoView({ block: 'nearest' });
          leaveBar?.querySelector<HTMLButtonElement>('button')?.focus();
        });
      }
      return false;
    });
  });

  let seenLanguage = untrack(() => i18n.language);
  $effect(() => {
    const language = i18n.language;
    untrack(() => {
      if (language !== seenLanguage) {
        seenLanguage = language;
        void drill.load();
        if (runId !== undefined) {
          void drill.loadReport(runId);
        }
      }
    });
  });

  $effect(() => {
    const wanted = runId ?? latest?.id ?? null;
    untrack(() => {
      if (wanted !== null && drill.report.data?.run.id !== wanted) {
        void drill.loadReport(wanted);
      }
    });
  });

  function leave(): void {
    const target = leaving;
    leaving = null;
    if (target !== null) {
      drill.discard();
      router.navigate(target);
    }
  }

  function setRepeat(repeat: ScheduleRepeat): void {
    if (form === null) {
      return;
    }
    drill.update(repeat === 'cron' && form.cron.trim() === '' ? { repeat, cron: cronOf(form) } : { repeat });
  }

  function toggleDay(day: DayOfWeek): void {
    if (form === null) {
      return;
    }
    const days = form.days.includes(day) ? form.days.filter((item) => item !== day) : [...form.days, day];
    drill.update({ days: weekdays.filter((item) => days.includes(item)) });
  }

  function toggleDatabase(name: string, on: boolean): void {
    if (form === null) {
      return;
    }
    drill.update({ databases: on ? [...form.databases.filter((item) => item !== name), name] : form.databases.filter((item) => item !== name) });
  }

  function duration(ms: number | null | undefined): string {
    return ms == null ? t('drill.none') : formatDuration(ms / 1000, (count) => t('duration.days', { count }));
  }

  function age(seconds: number | null | undefined): string {
    if (seconds == null) {
      return t('drill.none');
    }
    return seconds < 60 ? t('drill.age.underMinute') : longMinutes(Math.floor(seconds / 60), kit);
  }

  function outcomeTone(outcome: string): string {
    return outcome === 'failed' || outcome === 'timed-out' ? 'tx-bad' : outcome === 'completed-with-errors' || outcome === 'skipped' || outcome === 'cancelled' ? 'tx-warn' : '';
  }

  function runTitle(run: DrillRun): string {
    return t(`drill.outcome.${run.outcome}`);
  }

  function startedBy(run: DrillRun): string {
    return run.trigger === 'schedule' ? t('drill.trigger.schedule') : run.startedBy;
  }

  function selectionHint(selection: DrillSelection): string {
    if (plan === null) {
      return '';
    }
    if (selection === 'one-at-a-time') {
      const next = plan.nextDatabases[0];
      if (next === undefined) {
        return t('drill.hint.nothing');
      }
      const proven = plan.candidates.find((candidate) => candidate.name === next)?.lastProvenUtc ?? null;
      return proven == null ? t('drill.hint.nextNever', { database: next }) : t('drill.hint.nextProven', { database: next, time: formatUtc(proven) });
    }
    if (selection === 'all') {
      return i18n.plural('drill.hint.all', plan.candidates.filter((candidate) => candidate.restorable).length);
    }
    return t('drill.hint.chosen');
  }
</script>

{#if leaving !== null}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="drill-leave-title" bind:this={leaveBar}>
    <div class="stack">
      <strong id="drill-leave-title">{t('jobs.leave.title')}</strong>
      <span>{t('drill.leave.text')}</span>
    </div>
    <div class="tb">
      <button type="button" onclick={() => (leaving = null)}>{t('jobs.leave.stay')}</button>
      <button type="button" onclick={leave}>{t('jobs.leave.go')}</button>
    </div>
  </div>
{/if}

{#if runId !== undefined}
  <DrillReportView {drill} {runId} sourceId={page.id} />
{:else if plan === null || form === null}
  <div class="content"><StateMessage status={drill.plan.status} error={drill.plan.error} /></div>
{:else}
  <form class="content boxes" aria-label={t('drill.formLabel')} onsubmit={(event) => event.preventDefault()}>
    <section class="box" aria-labelledby="drill-latest-title">
      <h2 id="drill-latest-title">{t('drill.latest.title')}{#if latest !== null}<span class="mono">{formatUtc(latest.startedUtc)}</span>{/if}</h2>
      {#if latest === null}
        <p class="msg">{t('drill.latest.none')}</p>
        <p class="hint padded">{t('drill.latest.noneHint')}</p>
      {:else}
        <p class="msg">
          <strong class={outcomeTone(latest.outcome)}>{runTitle(latest)}</strong>
          {#if latest.outcome === 'running'}{t('drill.latest.runningText')}{:else}{i18n.plural('drill.latest.text', latest.databases, { passed: latest.passed })}{/if}
          {#if latest.error}<span class="tx-bad">{latest.error.message}</span>{/if}
          {#if latest.error?.fix != null}<span class="sub block">{latest.error.fix}</span>{/if}
        </p>
        {#if latestReport !== null && latestReport.items.length > 0}
          <table class="fit">
            <caption class="sr-only">{t('drill.latest.title')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('drill.col.database')}</th>
                <th scope="col">{t('drill.col.outcome')}</th>
                <th scope="col" class="num">{t('drill.col.age')}</th>
                <th scope="col" class="num">{t('drill.col.total')}</th>
                <th scope="col">{t('drill.col.check')}</th>
              </tr>
            </thead>
            <tbody>
              {#each latestReport.items as item (item.database)}
                <tr>
                  <th scope="row" class="mono">{item.database}</th>
                  <td class={outcomeTone(item.outcome)}>{t(`drill.item.${item.outcome}`)}</td>
                  <td class="num">{age(item.pointAgeSeconds)}</td>
                  <td class="n mono">{duration(item.totalMs)}</td>
                  <td>{item.checkOutcome == null || item.checkOutcome === 'not-run' ? t('drill.check.notRun') : t(`drill.check.${item.checkOutcome}`)}</td>
                </tr>
              {/each}
            </tbody>
          </table>
        {/if}
        <div class="tb padded">
          <a class="button-link" href={hrefFor({ name: 'source', id: page.id, tab: 'drills', runId: latest.id })}>{t('drill.openReport')}</a>
        </div>
      {/if}
    </section>

    <section class="box" aria-labelledby="drill-plan-title">
      <h2 id="drill-plan-title">{t('drill.plan.title')}<span>{drill.dirty ? t('drill.plan.changed') : plan.stored ? t('drill.plan.saved') : t('drill.plan.default')}</span></h2>
      <fieldset class="plain" disabled={readonly}>
        <legend class="sr-only">{t('drill.plan.title')}</legend>
        <div class="f">
          <span id="d-enabled">{t('drill.field.enabled')}</span>
          <div class="stack">
            <label class="opt"><input type="checkbox" role="switch" class="sw" aria-labelledby="d-enabled" aria-describedby="d-enabled-hint" checked={form.enabled} onchange={(event) => drill.update({ enabled: event.currentTarget.checked })} /></label>
            <span class="hint" id="d-enabled-hint">{form.enabled ? t('drill.field.enabledOn') : t('drill.field.enabledOff')}</span>
          </div>

          <span id="d-rep">{t('jobs.editor.repeats')}</span>
          <Segmented name="d-rep" label={t('jobs.editor.repeats')} options={repeatChoices} value={form.repeat === 'cron' ? 'cron' : 'on-days'} onchange={setRepeat} />

          {#if form.repeat === 'cron'}
            <label for="d-cron">{t('jobs.editor.cron')}</label>
            <div class="stack">
              <input id="d-cron" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.cron} aria-invalid={drill.issue('schedule.cron') !== null} aria-describedby="d-cron-hint" oninput={(event) => drill.update({ cron: event.currentTarget.value })} />
              <span class="hint" id="d-cron-hint">{t('jobs.editor.cronHint', { zone: plan.timeZone })}</span>
            </div>
            {#if drill.issue('schedule.cron') !== null}<p class="error">{drill.issue('schedule.cron')}</p>{/if}
          {:else}
            <span id="d-days">{t('jobs.editor.days')}</span>
            <div class="stack">
              <div class="seg toggles" role="group" aria-labelledby="d-days">
                {#each weekdays as day (day)}
                  <button type="button" aria-pressed={form.days.includes(day)} title={t(`day.${day}`)} onclick={() => toggleDay(day)}>{t(`day.short.${day}`)}</button>
                {/each}
              </div>
              <span class="hint">{form.days.length === 0 ? t('jobs.editor.noDays') : daysText(form.days, kit)}</span>
            </div>
            {#if drill.issue('schedule.days') !== null}<p class="error">{drill.issue('schedule.days')}</p>{/if}

            <label for="d-at">{t('jobs.editor.at')}</label>
            <div class="stack">
              <input id="d-at" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={form.at} aria-invalid={drill.issue('schedule.at') !== null} aria-describedby="d-at-hint" oninput={(event) => drill.update({ at: event.currentTarget.value })} />
              <span class="hint" id="d-at-hint">{t('jobs.editor.zone', { zone: plan.timeZone })}</span>
            </div>
            {#if drill.issue('schedule.at') !== null}<p class="error">{drill.issue('schedule.at')}</p>{/if}
          {/if}

          <label for="d-sel">{t('drill.field.databases')}</label>
          <div class="stack">
            <select id="d-sel" class="narrow" value={form.selection} aria-describedby="d-sel-hint" onchange={(event) => drill.update({ selection: event.currentTarget.value as DrillSelection })}>
              {#each selectionChoices as choice (choice.value)}<option value={choice.value}>{choice.label}</option>{/each}
            </select>
            <span class="hint" id="d-sel-hint">{selectionHint(form.selection)}</span>
            {#if form.selection === 'chosen'}
              {#if plan.candidates.length === 0}
                <span class="hint">{t('drill.hint.nothing')}</span>
              {:else}
                <div class="swl picker" role="group" aria-label={t('drill.field.pick')}>
                  {#each plan.candidates as candidate (candidate.name)}
                    <label>
                      <span class="stack"><span class="mono">{candidate.name}</span><span class="hint">{candidate.lastProvenUtc == null ? t('drill.hint.neverProven') : t('drill.hint.proven', { time: formatUtc(candidate.lastProvenUtc) })}{#if !candidate.restorable}, {t('drill.hint.notRestorable')}{/if}</span></span>
                      <input type="checkbox" role="switch" class="sw" checked={form.databases.includes(candidate.name)} onchange={(event) => toggleDatabase(candidate.name, event.currentTarget.checked)} />
                    </label>
                  {/each}
                </div>
              {/if}
            {/if}
          </div>
          {#if drill.issue('databases') !== null}<p class="error">{drill.issue('databases')}</p>{/if}

          <label for="d-target">{t('drill.field.target')}</label>
          <div class="stack">
            <select id="d-target" class="narrow" value={form.target} aria-describedby="d-target-hint" onchange={(event) => drill.update({ target: event.currentTarget.value })}>
              {#each plan.servers as server (server.id)}<option value={server.id}>{server.current ? t('drill.target.self', { name: server.name }) : server.name}</option>{/each}
            </select>
            <span class="hint" id="d-target-hint">{t('drill.field.targetHint')}</span>
          </div>
          {#if drill.issue('targetSourceId') !== null}<p class="error">{drill.issue('targetSourceId')}</p>{/if}

          <span id="d-check">{t('drill.field.check')}</span>
          <div class="stack">
            <label class="opt"><input type="checkbox" role="switch" class="sw" aria-labelledby="d-check" aria-describedby="d-check-hint" disabled={!plan.checkAvailable} checked={form.check && plan.checkAvailable} onchange={(event) => drill.update({ check: event.currentTarget.checked })} /><span>{plan.checkName ?? t('drill.field.checkGeneric')}</span></label>
            <span class="hint" id="d-check-hint">{plan.checkAvailable ? t('drill.field.checkHint') : (plan.checkUnavailable?.message ?? '')}</span>
          </div>

          <label for="d-hours">{t('drill.field.maxHours')}</label>
          <div class="stack">
            <select id="d-hours" class="narrow" value={String(form.maxHours)} aria-describedby="d-hours-hint" onchange={(event) => drill.update({ maxHours: Number(event.currentTarget.value) })}>
              {#each hoursChoices(form.maxHours) as hours (hours)}<option value={String(hours)}>{i18n.plural('jobs.long.hours', hours)}</option>{/each}
            </select>
            <span class="hint" id="d-hours-hint">{t('drill.field.maxHoursHint')}</span>
          </div>
          {#if drill.issue('maxHours') !== null}<p class="error">{drill.issue('maxHours')}</p>{/if}

          <span id="d-notify">{t('drill.field.notify')}</span>
          <div class="stack">
            <Segmented name="d-notify" label={t('drill.field.notify')} options={notifyChoices} value={form.notify} describedby="d-notify-hint" onchange={(value) => drill.update({ notify: value })} />
            <span class="hint" id="d-notify-hint">{t('drill.field.notifyHint')}</span>
          </div>

          <span>{t('drill.field.next')}</span>
          <div class="stack">
            <span class={['value', { mono: plan.nextRunUtc != null }]}>{plan.nextRunUtc == null ? t('drill.field.nextNone') : formatUtc(plan.nextRunUtc)}</span>
            {#if drill.dirty}<span class="hint">{t('drill.field.nextUnsaved')}</span>{/if}
          </div>
        </div>
      </fieldset>
      <div class="tb padded">
        {#if canAdminister}
          <button type="button" class="pri" disabled={!drill.dirty || drill.saving} onclick={() => void drill.save()}>{drill.saving ? t('busy.saving') : t('drill.save')}</button>
          <button type="button" disabled={!drill.dirty || drill.saving} onclick={() => drill.discard()}>{t('drill.discard')}</button>
        {/if}
        {#if canOperate}
          <button type="button" disabled={busy} aria-describedby="d-start-hint" onclick={() => void drill.start()}>{busy ? t('drill.starting') : t('drill.start')}</button>
        {/if}
      </div>
      {#if canOperate}<p class="hint padded" id="d-start-hint">{drill.dirty ? t('drill.startUnsaved') : t('drill.startHint')}</p>{/if}
      {#if drill.saveResult !== null}<ActionResult outcome={drill.saveResult()} tasks={false} />{/if}
      {#if drill.runResult !== null}<ActionResult outcome={drill.runResult()} />{/if}
      {#if drill.runResult !== null && drill.watching === null && runs[0] !== undefined}
        <div class="tb padded"><a class="button-link" href={hrefFor({ name: 'source', id: page.id, tab: 'drills', runId: runs[0].id })}>{t('drill.openReport')}</a></div>
      {/if}
    </section>

    <section class="box wide" aria-labelledby="drill-history-title">
      <h2 id="drill-history-title">{t('drill.history.title')}{#if drill.runs.data !== null}<span>{i18n.plural('drill.history.count', drill.runs.data.total)}</span>{/if}</h2>
      {#if drill.runs.data === null}
        <StateMessage status={drill.runs.status} error={drill.runs.error} />
      {:else if runs.length === 0}
        <p class="msg">{t('drill.history.none')}</p>
      {:else}
        <table>
          <caption class="sr-only">{t('drill.history.title')}</caption>
          <thead>
            <tr>
              <th scope="col">{t('drill.col.started')}</th>
              <th scope="col">{t('drill.col.startedBy')}</th>
              <th scope="col">{t('drill.col.target')}</th>
              <th scope="col" class="num">{t('drill.col.databases')}</th>
              <th scope="col">{t('drill.col.outcome')}</th>
              <th scope="col" class="num">{t('drill.col.longest')}</th>
              <th scope="col"><span class="sr-only">{t('drill.openReport')}</span></th>
            </tr>
          </thead>
          <tbody>
            {#each runs as run (run.id)}
              <tr>
                <th scope="row" class="mono">{formatUtc(run.startedUtc)}</th>
                <td>{startedBy(run)}</td>
                <td>{run.targetSourceName}</td>
                <td class="num">{t('drill.history.passed', { passed: i18n.number(run.passed), total: i18n.number(run.databases) })}</td>
                <td class={outcomeTone(run.outcome)}>{runTitle(run)}</td>
                <td class="n mono">{duration(run.longestMs)}</td>
                <td><a href={hrefFor({ name: 'source', id: page.id, tab: 'drills', runId: run.id })}>{t('drill.report')}</a></td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    </section>
  </form>
{/if}
