<script lang="ts">
  import type { TargetKeep } from '../../../lib/api/types';
  import { formatBytes } from '../../../lib/format';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import Segmented from '../../Segmented.svelte';
  import { lockText, materializeTargets, reachText, retentionForm, retentionText, zonedShort, type JobDraft, type RetentionForm, type TextKit } from '../../../lib/jobs';
  import type { JobsPageState } from '../../../lib/jobsPage.svelte';
  import { retentionFieldsOf, retentionModes, type RetentionMode, type TierKey } from '../../../lib/retention';

  interface Props {
    jobs: JobsPageState;
    draft: JobDraft;
    canAdminister: boolean;
  }

  let { jobs, draft, canAdminister }: Props = $props();

  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const index = $derived(jobs.drafts.findIndex((item) => item.key === draft.key));
  const rows = $derived(jobs.plan !== null && jobs.plan.keep.length === jobs.drafts.length ? (jobs.plan.keep[index]?.targets ?? null) : null);
  let editing = $state<string | null>(null);
  const modes = $derived(retentionModes.map((mode) => ({ value: mode, label: t(`addTarget.retention.mode.${mode}`) })));
  const tiers: { key: TierKey; label: string }[] = [
    { key: 'keepDaily', label: 'jobs.keep.daily' },
    { key: 'keepWeekly', label: 'jobs.keep.weekly' },
    { key: 'keepMonthly', label: 'jobs.keep.monthly' },
    { key: 'keepYearly', label: 'jobs.keep.yearly' }
  ];

  function entryFor(targetId: string): { enabled: boolean; retention: RetentionForm | null } | null {
    return draft.form.targets?.find((target) => target.targetId === targetId) ?? null;
  }

  function writes(row: TargetKeep): boolean {
    const entry = entryFor(row.targetId);
    return entry === null ? row.writeHere : entry.enabled && row.targetEnabled;
  }

  function change(row: TargetKeep, patch: Partial<{ enabled: boolean; retention: RetentionForm | null }>): void {
    if (rows === null) {
      return;
    }
    const targets = materializeTargets(draft.form, rows).map((target) => (target.targetId === row.targetId ? { ...target, ...patch } : target));
    if (!targets.some((target) => target.targetId === row.targetId)) {
      targets.push({ targetId: row.targetId, enabled: true, retention: null, ...patch });
    }
    jobs.update(draft.key, { targets });
  }

  function startEditing(row: TargetKeep): void {
    const entry = entryFor(row.targetId);
    if (entry?.retention == null) {
      change(row, { retention: retentionFieldsOf(row.retention) });
    }
    editing = row.targetId;
  }

  function setRetention(row: TargetKeep, patch: Partial<RetentionForm>): void {
    const current = entryFor(row.targetId)?.retention ?? retentionForm(row.retention) ?? retentionFieldsOf(null);
    change(row, { retention: { ...current, ...patch } });
  }

  function sourceText(row: TargetKeep): string {
    const entry = entryFor(row.targetId);
    if (entry !== null && entry.retention !== null) {
      return t('jobs.keep.fromJob');
    }
    return row.retentionSource === 'job' && entry === null ? t('jobs.keep.fromJob') : row.retentionSource === 'default' ? t('jobs.keep.fromDefault') : t('jobs.keep.fromTarget');
  }

  function issueFor(row: TargetKeep): string | null {
    const position = draft.form.targets?.findIndex((target) => target.targetId === row.targetId) ?? -1;
    return position < 0 ? null : (jobs.issueText(draft, `targets[${position}].retention`) ?? jobs.issueText(draft, `targets[${position}].retention.keepDaily`));
  }
</script>

<section class="box wide" class:recalc={jobs.planning} aria-label={t('jobs.keep.title')} aria-busy={jobs.planning}>
  <h2>{t('jobs.keep.title')}<span>{jobs.planning ? t('jobs.recalculating') : t('jobs.keep.aside')}</span></h2>
  {#if rows === null}
    {#if jobs.planError !== null}
      <p class="msg err" role="alert">{jobs.planError.title}</p>
    {:else}
      <p class="msg" role="status">{t('state.loading')}</p>
    {/if}
  {:else}
    <table class="keep calc">
      <thead>
        <tr>
          <th scope="col">{t('jobs.keep.target')}</th>
          <th scope="col">{t('jobs.keep.keep')}</th>
          <th scope="col">{t('jobs.keep.lock')}</th>
          <th scope="col" class="num">{t('jobs.keep.now')}</th>
          <th scope="col" class="num">{t('jobs.keep.full')}</th>
          <th scope="col">{t('jobs.keep.oldest')}</th>
          <th scope="col" class="num">{t('jobs.keep.write')}</th>
        </tr>
      </thead>
      <tbody>
        {#each rows as row (row.targetId)}
          {@const on = writes(row)}
          {@const entry = entryFor(row.targetId)}
          {@const problem = issueFor(row)}
          <tr>
            <th scope="row">{row.targetName}{#if !row.targetEnabled}<span class="sub block">{t('jobs.keep.targetDisabled')}</span>{/if}</th>
            <td class="wrap">
              {#if !on}
                <span class="sub">{t('jobs.keep.notUsed')}</span>
              {:else}
                {retentionText(row.retention, kit)}
                <span class="sub block">{sourceText(row)}</span>
                {#if canAdminister && editing !== row.targetId}<span class="tb below"><button type="button" onclick={() => startEditing(row)}>{t('jobs.keep.change')}</button></span>{/if}
              {/if}
            </td>
            <td class="wrap">{lockText(row.lock, kit)}</td>
            <td class="num">{row.storedBytes > 0 ? formatBytes(row.storedBytes, i18n.language) : t('jobs.keep.nothing')}</td>
            <td class="num wrap">
              {#if !on || row.projectedBytes == null}
                <span class="sub">{t('jobs.keep.na')}</span>
              {:else if row.projectionBasis === 'estimate' && (jobs.plan?.give.databases.length ?? 0) === 0}
                <span class="sub">{t('jobs.keep.unknown')}</span>
              {:else}
                {row.projectionIsEstimate ? t('jobs.keep.about', { size: formatBytes(row.projectedBytes, i18n.language) }) : formatBytes(row.projectedBytes, i18n.language)}
                <span class="sub block">{row.projectionBasis === 'estimate' ? i18n.plural('jobs.keep.basisEstimate', row.projectedRestorePoints ?? 0) : i18n.plural('jobs.keep.basisAverage', row.projectedRestorePoints ?? 0)}</span>
              {/if}
            </td>
            <td class="wrap">
              {#if !on}
                <span class="sub">{t('jobs.keep.na')}</span>
              {:else}
                {reachText(row.retention, kit)}
                {#if row.oldestPointUtc}<span class="sub block">{t('jobs.keep.oldestNow')} <span class="mono">{zonedShort(row.oldestPointUtc, jobs.zone)}</span></span>{:else}<span class="sub block">{t('jobs.keep.noneYet')}</span>{/if}
              {/if}
            </td>
            <td class="num">
              <input
                type="checkbox"
                role="switch"
                class="sw"
                aria-label={t('jobs.keep.writeAria', { name: row.targetName })}
                checked={on}
                disabled={!canAdminister || !row.targetEnabled}
                onchange={(event) => change(row, { enabled: event.currentTarget.checked })} />
            </td>
          </tr>
          {#if editing === row.targetId && on}
            <tr class="editrow">
              <td colspan="7">
                <div class="f short" role="group" aria-label={t('jobs.keep.editLabel', { name: row.targetName })}>
                  <span id="k-{row.targetId}-mode">{t('addTarget.retention.mode')}</span>
                  <Segmented name="k-{row.targetId}-mode" label={t('addTarget.retention.mode')} options={modes} value={entry?.retention?.retentionMode ?? 'days'} onchange={(value: RetentionMode) => setRetention(row, { retentionMode: value })} />
                  {#if (entry?.retention?.retentionMode ?? 'days') === 'days'}
                    <label for="k-{row.targetId}-days">{t('addTarget.retention.daysLabel')}</label>
                    <input id="k-{row.targetId}-days" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={entry?.retention?.keepDays ?? ''} aria-invalid={problem !== null} oninput={(event) => setRetention(row, { keepDays: event.currentTarget.value })} />
                  {:else}
                    {#each tiers as tier (tier.key)}
                      <label for="k-{row.targetId}-{tier.key}">{t(tier.label)}</label>
                      <input id="k-{row.targetId}-{tier.key}" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={entry?.retention?.[tier.key] ?? ''} aria-invalid={problem !== null} oninput={(event) => setRetention(row, { [tier.key]: event.currentTarget.value })} />
                    {/each}
                  {/if}
                  {#if problem !== null}<p class="error">{problem}</p>{/if}
                  <span></span>
                  <span class="hint">{t('jobs.keep.editHint')}</span>
                  <span></span>
                  <div class="tb">
                    <button type="button" onclick={() => (editing = null)}>{t('jobs.keep.done')}</button>
                    <button type="button" onclick={() => { change(row, { retention: null }); editing = null; }}>{t('jobs.keep.useTarget')}</button>
                  </div>
                </div>
              </td>
            </tr>
          {/if}
        {/each}
      </tbody>
    </table>
  {/if}
  <p class="msg sep">{t('jobs.keep.newest')}</p>
</section>
