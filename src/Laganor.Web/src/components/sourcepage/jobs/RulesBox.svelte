<script lang="ts">
  import type { DayOfWeek } from '../../../lib/api/types';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import { alertChoices, daysText, retryChoices, stopChoices, windowText, type JobDraft, type TextKit, type WindowForm } from '../../../lib/jobs';
  import type { JobsPageState } from '../../../lib/jobsPage.svelte';
  import { weekdays } from '../../../lib/targetForm';

  interface Props {
    jobs: JobsPageState;
    draft: JobDraft;
    canAdminister: boolean;
  }

  let { jobs, draft, canAdminister }: Props = $props();

  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const form = $derived(draft.form);
  const window = $derived(jobs.windowForm);
  const windowChanged = $derived(JSON.stringify(jobs.windowForm) !== JSON.stringify(jobs.windowBase));
  const copyOnly = $derived((jobs.options.data?.supportsCopyOnly ?? false) && form.kind === 'full');
  let editingWindow = $state(false);
  const defaultWindow: WindowForm = { days: [...weekdays], from: '22:00', to: '06:00' };
  const windowIssue = $derived(jobs.issueText(null, 'window.days') ?? jobs.issueText(null, 'window.from') ?? jobs.issueText(null, 'window.to') ?? jobs.issueText(null, 'window'));

  function setOnlyInWindow(on: boolean): void {
    jobs.update(draft.key, { onlyInWindow: on });
    if (on && window === null) {
      jobs.setWindow({ ...defaultWindow, days: [...defaultWindow.days] });
      editingWindow = true;
    }
  }

  function patchWindow(patch: Partial<WindowForm>): void {
    jobs.setWindow({ ...(window ?? defaultWindow), ...patch });
  }

  function toggleDay(day: DayOfWeek): void {
    const current = window ?? defaultWindow;
    const days = current.days.includes(day) ? current.days.filter((item) => item !== day) : [...current.days, day];
    patchWindow({ days: weekdays.filter((item) => days.includes(item)) });
  }

  function removeWindow(): void {
    jobs.setWindow(null);
    editingWindow = false;
    for (const item of jobs.drafts) {
      if (item.form.onlyInWindow) {
        jobs.update(item.key, { onlyInWindow: false });
      }
    }
  }

  function retryChange(value: string): void {
    const [attempts, delay] = value.split(':').map(Number) as [number, number];
    jobs.update(draft.key, { retryAttempts: attempts, retryDelay: delay });
  }

  function parseChoice(value: string): number | null {
    return value === '' ? null : Number(value);
  }

  const ruleIssues = $derived(jobs.otherIssues(draft, ['name', 'kind', 'schedule', 'scope', 'parallelism', 'targets']));
</script>

<section class="box" aria-label={t('jobs.rules.title')}>
  <h2>{t('jobs.rules.title')}</h2>
  <fieldset class="plain" disabled={!canAdminister}>
    <legend class="sr-only">{t('jobs.rules.title')}</legend>
    <div class="swl">
      <label>
        <span class="stack">
          <span>{window === null ? t('jobs.rules.windowNone') : t('jobs.rules.window', { window: `${window.from} ${t('jobs.window.to')} ${window.to}` })}</span>
          {#if window === null}<span class="hint">{t('jobs.rules.windowNoneHint')}</span>{:else if form.onlyInWindow}<span class="hint">{t('jobs.rules.windowOnHint')}</span>{/if}
        </span>
        <input type="checkbox" role="switch" class="sw" checked={form.onlyInWindow} onchange={(event) => setOnlyInWindow(event.currentTarget.checked)} />
      </label>
      <label>
        <span>{t('jobs.rules.verify')}</span>
        <input type="checkbox" role="switch" class="sw" checked={form.verifyAfterBackup} onchange={(event) => jobs.update(draft.key, { verifyAfterBackup: event.currentTarget.checked })} />
      </label>
      <label>
        <span class="stack">
          <span>{t('jobs.rules.fullFirst')}</span>
          {#if form.kind === 'full'}<span class="hint">{t('jobs.rules.fullFirstFull')}</span>{:else if !form.fullWhenChainBroken}<span class="hint">{t('jobs.rules.fullFirstOff')}</span>{/if}
        </span>
        <input type="checkbox" role="switch" class="sw" checked={form.fullWhenChainBroken} onchange={(event) => jobs.update(draft.key, { fullWhenChainBroken: event.currentTarget.checked })} />
      </label>
      <label>
        <span>{t('jobs.rules.missed')}</span>
        <input type="checkbox" role="switch" class="sw" checked={form.runMissedStart} onchange={(event) => jobs.update(draft.key, { runMissedStart: event.currentTarget.checked })} />
      </label>
      {#if copyOnly}
        <label>
          <span class="stack">
            <span>{t('jobs.rules.copyOnly')}</span>
            {#if form.copyOnly === null}<span class="hint">{t('jobs.rules.copyOnlyDefault')}</span>{/if}
            {#if form.copyOnly !== false && jobs.drafts.some((item) => item.form.kind === 'differential')}<span class="hint tx-warn">{t('jobs.rules.copyOnlyDependents')}</span>{/if}
          </span>
          <input type="checkbox" role="switch" class="sw" checked={form.copyOnly === true} onchange={(event) => jobs.update(draft.key, { copyOnly: event.currentTarget.checked })} />
        </label>
      {/if}
    </div>
    <div class="f sep">
      <span id="j-window-label">{t('jobs.rules.windowLabel')}</span>
      <div class="stack">
        <span class="value">{window === null ? t('jobs.rules.noWindow') : windowText(window, kit)}</span>
        {#if windowChanged}<span class="hint tx-warn">{t('jobs.rules.windowUnsaved')}</span>{:else}<span class="hint">{t('jobs.rules.windowHint')}</span>{/if}
        {#if canAdminister && !editingWindow}
          <span class="tb"><button type="button" onclick={() => { if (window === null) { jobs.setWindow({ ...defaultWindow, days: [...defaultWindow.days] }); } editingWindow = true; }}>{window === null ? t('jobs.rules.setWindow') : t('jobs.rules.changeWindow')}</button></span>
        {/if}
      </div>
      {#if editingWindow && window !== null}
        <span id="w-days">{t('jobs.rules.windowDays')}</span>
        <div class="stack">
          <div class="seg toggles" role="group" aria-labelledby="w-days">
            {#each weekdays as day (day)}
              <button type="button" aria-pressed={window.days.includes(day)} title={t(`day.${day}`)} onclick={() => toggleDay(day)}>{t(`day.short.${day}`)}</button>
            {/each}
          </div>
          <span class="hint">{window.days.length === 0 ? t('jobs.editor.noDays') : daysText(window.days, kit)}</span>
        </div>
        <label for="w-from">{t('jobs.rules.windowFrom')}</label>
        <div class="stack">
          <div class="row nowrap">
            <input id="w-from" type="text" class="mono num" value={window.from} aria-invalid={windowIssue !== null} oninput={(event) => patchWindow({ from: event.currentTarget.value })} />
            <span class="unit">{t('jobs.window.to')}</span>
            <input id="w-to" type="text" class="mono num" value={window.to} aria-label={t('jobs.rules.windowTo')} aria-invalid={windowIssue !== null} oninput={(event) => patchWindow({ to: event.currentTarget.value })} />
          </div>
          <span class="hint">{t('jobs.rules.windowZone', { zone: jobs.zone })}</span>
        </div>
        {#if windowIssue !== null}<p class="error">{windowIssue}</p>{/if}
        <span></span>
        <div class="tb">
          <button type="button" onclick={() => (editingWindow = false)}>{t('jobs.rules.windowDone')}</button>
          <button type="button" onclick={removeWindow}>{t('jobs.rules.removeWindow')}</button>
        </div>
      {/if}

      <label for="j-retry">{t('jobs.rules.retry')}</label>
      <select id="j-retry" class="narrow" value="{form.retryAttempts}:{form.retryAttempts === 0 ? 0 : form.retryDelay}" onchange={(event) => retryChange(event.currentTarget.value)}>
        {#each retryChoices(form.retryAttempts, form.retryDelay, kit) as choice (choice.value)}<option value={choice.value}>{choice.label}</option>{/each}
      </select>
      <label for="j-alert">{t('jobs.rules.alert')}</label>
      <select id="j-alert" class="narrow" value={form.alertAfter === null ? '' : String(form.alertAfter)} onchange={(event) => jobs.update(draft.key, { alertAfter: parseChoice(event.currentTarget.value) })}>
        {#each alertChoices(form.alertAfter, kit) as choice (choice.value)}<option value={choice.value === null ? '' : String(choice.value)}>{choice.label}</option>{/each}
      </select>
      <label for="j-stop">{t('jobs.rules.stop')}</label>
      <select id="j-stop" class="narrow" value={form.stopAfter === null ? '' : String(form.stopAfter)} onchange={(event) => jobs.update(draft.key, { stopAfter: parseChoice(event.currentTarget.value) })}>
        {#each stopChoices(form.stopAfter, kit) as choice (choice.value)}<option value={choice.value === null ? '' : String(choice.value)}>{choice.label}</option>{/each}
      </select>
      {#each ruleIssues as text, index (index)}<p class="error">{text}</p>{/each}
    </div>
  </fieldset>
</section>
