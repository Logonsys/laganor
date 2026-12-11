<script lang="ts">
  import type { DayOfWeek } from '../../lib/api/types';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { daysInRange, megabytes, validTime, weekdays, type RetryChoice } from '../../lib/targetForm';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  const form = $derived(target.form);
  const transfer = $derived(target.kind?.description.transfer ?? null);
  const zone = $derived(target.draft?.timeZone ?? null);
  const range = $derived(daysInRange(form.days));
  const daysText = $derived(
    range !== null && form.days.length > 2
      ? t('addTarget.transfer.dayRange', { first: t(`day.${range.first}`), last: t(`day.${range.last}`) })
      : weekdays.filter((day) => form.days.includes(day)).map((day) => t(`day.${day}`)).join(', ')
  );
  const limitIssue = $derived(
    issueFor(target.issues, 'bandwidthLimitBytesPerSecond') ?? (form.limitOn && megabytes(form.limitMegabytes) === null ? t('addTarget.transfer.limitInvalid') : null)
  );
  const timeIssue = $derived(
    issueFor(target.issues, 'bandwidthWindow.from') ??
      issueFor(target.issues, 'bandwidthWindow.to') ??
      issueFor(target.issues, 'bandwidthWindow.days') ??
      (form.limitOn && (!validTime(form.from) || !validTime(form.to)) ? t('addTarget.transfer.timeInvalid') : form.limitOn && form.days.length === 0 ? t('addTarget.transfer.daysRequired') : null)
  );
  const retryOptions: RetryChoice[] = ['retry-5', 'retry-3', 'none'];

  function toggleDay(day: DayOfWeek, on: boolean): void {
    const days = on ? [...form.days.filter((item) => item !== day), day] : form.days.filter((item) => item !== day);
    target.form = { ...target.form, days: weekdays.filter((item) => days.includes(item)) };
  }
</script>

<section class="box" aria-label={t('addTarget.transfer.label')}>
  <h2>{t('addTarget.transfer.title')}</h2>
  <div class="swl">
    <label><span>{t('addTarget.transfer.limitSwitch')}</span><input type="checkbox" role="switch" class="sw" checked={form.limitOn} onchange={(event) => (target.form = { ...target.form, limitOn: event.currentTarget.checked })} /></label>
  </div>
  <div class="f sep">
    {#if form.limitOn}
      <label for="t-bw">{t('addTarget.transfer.limit')}</label>
      <div class="row nowrap">
        <input id="t-bw" type="text" class="mono num" inputmode="decimal" autocomplete="off" value={form.limitMegabytes} aria-invalid={limitIssue !== null} aria-describedby="t-bw-unit" oninput={(event) => (target.form = { ...target.form, limitMegabytes: event.currentTarget.value })} />
        <span class="unit" id="t-bw-unit">{t('addTarget.transfer.unit')}</span>
      </div>
      {#if limitIssue !== null}<p class="error">{limitIssue}</p>{/if}
      <span id="t-days-label">{t('addTarget.transfer.days')}</span>
      <div class="stack">
        <div class="seg toggles" role="group" aria-labelledby="t-days-label">
          {#each weekdays as day (day)}
            <button type="button" aria-pressed={form.days.includes(day)} title={t(`day.${day}`)} onclick={() => toggleDay(day, !form.days.includes(day))}>{t(`day.short.${day}`)}</button>
          {/each}
        </div>
        <span class="hint">{daysText}</span>
      </div>
      <label for="t-from">{t('addTarget.transfer.from')}</label>
      <div class="stack">
        <div class="row nowrap">
          <input id="t-from" type="text" class="mono num" value={form.from} aria-invalid={timeIssue !== null} oninput={(event) => (target.form = { ...target.form, from: event.currentTarget.value })} />
          <span class="unit">{t('addTarget.transfer.to')}</span>
          <input type="text" class="mono num" value={form.to} aria-label={t('addTarget.transfer.toLabel')} aria-invalid={timeIssue !== null} oninput={(event) => (target.form = { ...target.form, to: event.currentTarget.value })} />
        </div>
        {#if zone !== null}<span class="hint">{t('addTarget.transfer.zone', { zone })}</span>{/if}
      </div>
      {#if timeIssue !== null}<p class="error">{timeIssue}</p>{/if}
    {/if}
    {#if transfer !== null && transfer.parallelUploadChoices.length > 0}
      <label for="t-par">{t('addTarget.transfer.parallel')}</label>
      <select id="t-par" value={form.parallel} onchange={(event) => (target.form = { ...target.form, parallel: event.currentTarget.value })}>
        {#each transfer.parallelUploadChoices as count (count)}<option value={String(count)}>{i18n.plural('addTarget.transfer.parts', count)}</option>{/each}
      </select>
    {:else}
      <span>{t('addTarget.transfer.parallel')}</span>
      <span class="value">{t('addTarget.transfer.oneStream')}</span>
    {/if}
    <label for="t-retry">{t('addTarget.transfer.retry')}</label>
    <select id="t-retry" value={form.retry} onchange={(event) => (target.form = { ...target.form, retry: event.currentTarget.value as RetryChoice })}>
      {#each retryOptions as option (option)}<option value={option}>{t(`addTarget.transfer.retry.${option}`)}</option>{/each}
    </select>
    {#if transfer !== null && transfer.storageClasses.length > 0}
      <label for="t-class">{t('addTarget.transfer.storageClass')}</label>
      <select id="t-class" value={form.storageClass} onchange={(event) => (target.form = { ...target.form, storageClass: event.currentTarget.value })}>
        {#each transfer.storageClasses as option (option.value)}<option value={option.value}>{option.label}</option>{/each}
      </select>
    {:else}
      <span>{t('addTarget.transfer.storageClass')}</span>
      <span class="value">{t('addTarget.transfer.noClasses')}</span>
    {/if}
  </div>
</section>
