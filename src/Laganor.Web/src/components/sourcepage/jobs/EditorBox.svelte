<script lang="ts">
  import Segmented from '../../Segmented.svelte';
  import type { DayOfWeek, JobScopeMode, ScheduleRepeat } from '../../../lib/api/types';
  import { resolveNames } from '../../../lib/databaseNames';
  import { formatBytes } from '../../../lib/format';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import {
    asJobKind,
    coversFor,
    cronOf,
    daysText,
    isDraftDirty,
    jobKinds,
    localWithDay,
    observesDaylightSaving,
    repeats,
    unitsInScope,
    withKind,
    type JobCover,
    type JobDraft,
    type JobKind,
    type TextKit
  } from '../../../lib/jobs';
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
  const options = $derived(jobs.options.data);
  const units = $derived(options?.units ?? null);
  const unitNames = $derived((units ?? []).map((unit) => unit.name));
  const chosen = $derived(resolveNames(form.databases, unitNames));
  const kindOptions = $derived(options?.kinds ?? []);
  const covers = $derived(coversFor(kindOptions, form.kind));
  const coverChoices = $derived(covers.map((cover) => ({ value: cover, label: t(`jobs.cover.${cover}`) })));
  const wholeServer = $derived(form.cover === 'instance');
  const kindChoices = $derived(
    jobKinds.map((kind) => ({
      value: kind,
      label: t(`jobs.kind.${kind}`),
      disabled: options !== null && !(kindOptions.find((option) => asJobKind(option.kind) === kind)?.supported ?? false)
    }))
  );
  const unsupported = $derived(kindOptions.filter((option) => !option.supported && option.kind !== 'incremental'));
  const meaning = $derived(kindOptions.find((option) => asJobKind(option.kind) === form.kind)?.meaning ?? '');
  const repeatChoices = $derived(repeats.map((repeat) => ({ value: repeat, label: t(`jobs.repeat.${repeat}`) })));
  const zone = $derived(jobs.zone);
  const dst = $derived(observesDaylightSaving(zone, new Date().getUTCFullYear()));
  const eligibility = $derived(kindOptions.find((option) => asJobKind(option.kind) === form.kind)?.eligibility ?? null);
  const preview = $derived(jobs.preview?.key === draft.key ? jobs.preview : null);
  const inScope = $derived(units === null ? null : unitsInScope(form, units));
  const leftOut = $derived(
    units === null ? [] : units.filter((unit) => unit.ineligible.some((entry) => entry.kind === form.kind)).map((unit) => ({ name: unit.name, reason: unit.ineligible.find((entry) => entry.kind === form.kind)?.reason.message ?? '' }))
  );
  const maxParallel = $derived(options?.maxParallelism ?? 16);
  const readonly = $derived(!canAdminister);
  const copyOnlyFulls = $derived(
    form.kind === 'differential' && (options?.supportsCopyOnly ?? false) ? jobs.drafts.filter((item) => item.form.kind === 'full' && item.form.enabled && item.form.copyOnly !== false) : []
  );
  const noBaseFull = $derived(copyOnlyFulls.length > 0 && !jobs.drafts.some((item) => item.form.kind === 'full' && item.form.enabled && item.form.copyOnly === false));

  function useAsBase(): void {
    for (const item of copyOnlyFulls) {
      jobs.update(item.key, { copyOnly: false });
    }
  }

  function issue(field: string): string | null {
    return jobs.issueText(draft, field);
  }

  function setKind(kind: JobKind): void {
    jobs.replaceForm(draft.key, withKind(form, kind, draft.scheduleTouched, jobs.eligibleScope(kind), jobs.covers(kind)));
  }

  function setRepeat(repeat: ScheduleRepeat): void {
    const patch: Partial<typeof form> = { repeat };
    if (repeat === 'cron' && form.cron.trim() === '') {
      patch.cron = cronOf(form);
    }
    if (repeat !== 'on-days' && repeat !== 'cron' && form.repeat !== repeat) {
      patch.interval = repeat === 'every-hours' ? '6' : '15';
    }
    jobs.update(draft.key, patch, true);
  }

  function toggleDay(day: DayOfWeek): void {
    const days = form.days.includes(day) ? form.days.filter((item) => item !== day) : [...form.days, day];
    jobs.update(draft.key, { days: weekdays.filter((item) => days.includes(item)) }, true);
  }

  function toggleDatabase(name: string, on: boolean): void {
    const others = form.databases.filter((item) => !resolveNames([item], unitNames).has(name));
    const databases = on ? [...others, name] : others;
    jobs.update(draft.key, { databases });
  }

  function scopeLabel(mode: JobScopeMode): string {
    if (mode === 'all') {
      return units === null ? t('jobs.scope.all') : t('jobs.scope.allCount', { count: i18n.number(units.length) });
    }
    if (mode === 'eligible') {
      const count = eligibility?.eligibleCount ?? null;
      const text = eligibility?.text ?? t('jobs.scope.eligible');
      return count === null ? text : t('jobs.scope.counted', { text, count: i18n.number(count) });
    }
    return t('jobs.scope.chosen');
  }

  const scopes = $derived<JobScopeMode[]>(eligibility !== null || form.scope === 'eligible' ? ['all', 'eligible', 'chosen'] : ['all', 'chosen']);
  const state = $derived(draft.base === null ? t('jobs.editor.new') : isDraftDirty(draft) ? t('jobs.editor.changed') : t('jobs.editor.saved'));
</script>

<section class="box" aria-label={t('jobs.editor.label')}>
  <h2>{form.name.trim() === '' ? t('jobs.unnamed') : form.name}<span>{state}</span></h2>
  <fieldset class="plain" disabled={readonly}>
    <legend class="sr-only">{t('jobs.editor.label')}</legend>
    <div class="f">
      <label for="j-name">{t('jobs.editor.name')}</label>
      <input id="j-name" type="text" class="narrow" autocomplete="off" value={form.name} aria-invalid={issue('name') !== null} oninput={(event) => jobs.update(draft.key, { name: event.currentTarget.value })} />
      {#if issue('name') !== null}<p class="error">{issue('name')}</p>{/if}

      <span id="j-type">{t('jobs.editor.type')}</span>
      <div class="stack">
        <Segmented name="j-type-{draft.key}" label={t('jobs.editor.type')} options={kindChoices} value={form.kind} describedby="j-type-hint" onchange={setKind} />
        <span class="hint" id="j-type-hint">{meaning}</span>
        {#if noBaseFull}
          <span class="hint tx-warn">{t('jobs.editor.copyOnlyBase', { names: copyOnlyFulls.map((item) => item.form.name).join(', ') })}</span>
          {#if canAdminister}<span class="tb"><button type="button" onclick={useAsBase}>{t('jobs.editor.useAsBase')}</button></span>{/if}
        {/if}
        {#each unsupported as option (option.kind)}<span class="hint">{t('jobs.editor.unsupported', { kind: t(`jobs.kind.${asJobKind(option.kind)}`), reason: option.reason?.message ?? '' })}</span>{/each}
      </div>
      {#if issue('kind') !== null}<p class="error">{issue('kind')}</p>{/if}

      {#if covers.length > 1 || wholeServer}
        <span id="j-cover">{t('jobs.editor.cover')}</span>
        <div class="stack">
          {#if covers.length > 1}
            <Segmented name="j-cover-{draft.key}" label={t('jobs.editor.cover')} options={coverChoices} value={form.cover} describedby="j-cover-hint" onchange={(cover: JobCover) => jobs.update(draft.key, { cover })} />
          {:else}
            <span class="value">{t('jobs.cover.instance')}</span>
          {/if}
          <span class="hint" id="j-cover-hint">{wholeServer ? (covers.length > 1 ? t('jobs.cover.instanceHint') : t('jobs.cover.instanceOnly')) : t('jobs.cover.databaseHint')}</span>
        </div>
        {#if issue('unit') !== null}<p class="error">{issue('unit')}</p>{/if}
      {/if}

      <span id="j-rep">{t('jobs.editor.repeats')}</span>
      <Segmented name="j-rep-{draft.key}" label={t('jobs.editor.repeats')} options={repeatChoices} value={form.repeat} onchange={setRepeat} />

      {#if form.repeat === 'cron'}
        <label for="j-cron">{t('jobs.editor.cron')}</label>
        <div class="stack">
          <input id="j-cron" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.cron} aria-invalid={issue('schedule.cron') !== null} aria-describedby="j-cron-hint" oninput={(event) => jobs.update(draft.key, { cron: event.currentTarget.value }, true)} />
          <span class="hint" id="j-cron-hint">{t('jobs.editor.cronHint', { zone })}</span>
        </div>
        {#if issue('schedule.cron') !== null}<p class="error">{issue('schedule.cron')}</p>{/if}
      {:else}
        {#if form.repeat !== 'on-days'}
          <label for="j-interval">{t('jobs.editor.every')}</label>
          <div class="row nowrap">
            <input id="j-interval" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={form.interval} aria-invalid={issue('schedule.interval') !== null} aria-describedby="j-interval-unit" oninput={(event) => jobs.update(draft.key, { interval: event.currentTarget.value }, true)} />
            <span class="unit" id="j-interval-unit">{form.repeat === 'every-hours' ? t('jobs.editor.hoursUnit') : t('jobs.editor.minutesUnit')}</span>
          </div>
          {#if issue('schedule.interval') !== null}<p class="error">{issue('schedule.interval')}</p>{/if}
        {/if}

        <span id="j-days">{t('jobs.editor.days')}</span>
        <div class="stack">
          <div class="seg toggles" role="group" aria-labelledby="j-days">
            {#each weekdays as day (day)}
              <button type="button" aria-pressed={form.days.includes(day)} title={t(`day.${day}`)} onclick={() => toggleDay(day)}>{t(`day.short.${day}`)}</button>
            {/each}
          </div>
          <span class="hint">{form.days.length === 0 ? t('jobs.editor.noDays') : daysText(form.days, kit)}</span>
        </div>
        {#if issue('schedule.days') !== null}<p class="error">{issue('schedule.days')}</p>{/if}

        <label for="j-at">{form.repeat === 'on-days' ? t('jobs.editor.at') : t('jobs.editor.from')}</label>
        <div class="stack">
          <input id="j-at" type="text" class={form.repeat === 'on-days' ? 'mono narrow' : 'mono num'} inputmode={form.repeat === 'on-days' ? 'text' : 'numeric'} autocomplete="off" value={form.at} aria-invalid={issue('schedule.at') !== null} aria-describedby="j-at-hint" oninput={(event) => jobs.update(draft.key, { at: event.currentTarget.value }, true)} />
          <span class="hint" id="j-at-hint">{form.repeat === 'on-days' ? `${t('jobs.editor.times')} ` : ''}{dst ? t('jobs.editor.zoneDst', { zone }) : t('jobs.editor.zone', { zone })}</span>
        </div>
        {#if issue('schedule.at') !== null}<p class="error">{issue('schedule.at')}</p>{/if}
      {/if}

      <span>{t('jobs.editor.next')}</span>
      <div class="stack">
        {#if preview?.preview}
          <span class="value mono">{preview.preview.occurrences.map((occurrence) => localWithDay(occurrence.local, kit)).join(', ')}</span>
          <span class="hint">{draft.base !== null && !isDraftDirty(draft) ? t('jobs.editor.nextSaved', { zone }) : t('jobs.editor.nextUnsaved', { zone })}</span>
        {:else if preview?.error}
          <span class="value tx-bad">{preview.error.title}</span>
        {:else if jobs.previewKey() === null}
          <span class="value sub">{t('jobs.editor.nextInvalid')}</span>
        {:else}
          <span class="value sub">{t('jobs.editor.nextLoading')}</span>
        {/if}
      </div>

      {#if wholeServer}
      <span>{t('jobs.editor.databases')}</span>
      <div class="stack">
        <span class="value">{units === null ? t('jobs.cover.every') : t('jobs.cover.everyCount', { count: i18n.number(units.length) })}</span>
        <span class="hint">{t('jobs.cover.everyHint')}</span>
      </div>
      {:else}
      <label for="j-scope">{t('jobs.editor.databases')}</label>
      <div class="stack">
        <select id="j-scope" class="narrow" value={form.scope} onchange={(event) => jobs.update(draft.key, { scope: event.currentTarget.value as JobScopeMode })}>
          {#each scopes as mode (mode)}<option value={mode}>{scopeLabel(mode)}</option>{/each}
        </select>
        {#if form.scope === 'all' && leftOut.length > 0}
          <span class="hint tx-warn">{t('jobs.editor.allWarn', { names: leftOut.map((item) => item.name).join(', '), reason: leftOut[0]?.reason ?? '' })}</span>
        {:else if form.scope === 'eligible' && leftOut.length > 0}
          <span class="hint">{t('jobs.editor.leftOut', { names: leftOut.map((item) => item.name).join(', '), reason: leftOut[0]?.reason ?? '' })}</span>
        {:else if form.scope === 'all'}
          <span class="hint">{t('jobs.editor.allHint')}</span>
        {/if}
        {#if options !== null && !options.unitsLive}<span class="hint">{t('jobs.editor.unitsFromCatalog')}</span>{/if}
        {#if form.scope === 'chosen'}
          {#if units === null || units.length === 0}
            <span class="hint">{t('jobs.editor.noUnits')}</span>
          {:else}
            <div class="swl picker" role="group" aria-label={t('jobs.editor.pick')}>
              {#each units as unit (unit.name)}
                {const blocked = $derived(unit.ineligible.find((entry) => entry.kind === form.kind))}
                <label>
                  <span class="stack"><span class="mono">{unit.name}</span><span class="hint">{formatBytes(unit.sizeBytes, i18n.language)}{#if blocked}, {blocked.reason.message}{/if}</span></span>
                  <input type="checkbox" role="switch" class="sw" checked={chosen.has(unit.name)} onchange={(event) => toggleDatabase(unit.name, event.currentTarget.checked)} />
                </label>
              {/each}
            </div>
            <span class="hint">{i18n.plural('jobs.editor.chosenCount', inScope?.length ?? 0)}</span>
          {/if}
        {/if}
      </div>
      {#if issue('scope.databases') !== null}<p class="error">{issue('scope.databases')}</p>{/if}

      <label for="j-par">{t('jobs.editor.parallel')}</label>
      <div class="stack">
        <select id="j-par" class="narrow" value={String(form.parallelism)} onchange={(event) => jobs.update(draft.key, { parallelism: Number(event.currentTarget.value) })}>
          {#each Array.from({ length: maxParallel }, (_, index) => index + 1) as count (count)}<option value={String(count)}>{i18n.plural('jobs.editor.parallelCount', count)}</option>{/each}
        </select>
      </div>
      {/if}
      {#each jobs.otherIssues(draft, ['name', 'kind', 'unit', 'schedule', 'scope', 'rules', 'retry', 'alertAfter', 'alertAfterMinutes', 'stopAfter', 'stopAfterMinutes', 'targets']) as text, index (index)}<p class="error">{text}</p>{/each}
    </div>
  </fieldset>
</section>
