<script lang="ts">
  import RetentionPreview from './RetentionPreview.svelte';
  import Segmented from './Segmented.svelte';
  import { i18n, t } from '../lib/i18n.svelte';
  import { retentionModes, retentionProblem, type RetentionFields, type RetentionMode, type RuleField, type TierKey } from '../lib/retention';
  import type { PreviewSchedule } from '../lib/retentionPreview';
  import { wholeNumber } from '../lib/targetForm';

  interface Props {
    id: string;
    fields: RetentionFields;
    onchange: (patch: Partial<RetentionFields>) => void;
    label?: string;
    short?: boolean;
    error?: string | null;
    tierIssue?: (key: RuleField) => string | null;
    zone?: string;
    schedule?: PreviewSchedule;
    preview?: boolean;
  }

  let { id, fields, onchange, label, short = false, error = null, tierIssue = () => null, zone, schedule, preview = true }: Props = $props();

  const tiers: { key: TierKey; suffix: string; text: string }[] = [
    { key: 'keepDaily', suffix: 'kd', text: 'daily' },
    { key: 'keepWeekly', suffix: 'kw', text: 'weekly' },
    { key: 'keepMonthly', suffix: 'km', text: 'monthly' },
    { key: 'keepYearly', suffix: 'ky', text: 'yearly' }
  ];

  const modes = $derived(retentionModes.map((mode) => ({ value: mode, label: t(`addTarget.retention.mode.${mode}`) })));
  const problem = $derived(retentionProblem(fields));
  const perDayIssue = $derived(tierIssue('keepPerDay'));

  function explain(value: string, text: string): string {
    const count = wholeNumber(value);
    if (count === null) {
      return t('addTarget.retention.invalid');
    }
    if (count === 0) {
      return t('addTarget.retention.none');
    }
    const perDay = wholeNumber(fields.keepPerDay) ?? 1;
    return text === 'daily' && perDay > 1 ? i18n.plural('addTarget.retention.dailyMany', count, { perDay }) : i18n.plural(`addTarget.retention.${text}`, count);
  }

  function daysHint(value: string): string {
    const count = wholeNumber(value);
    if (count === null) {
      return t('addTarget.retention.invalid');
    }
    return count < 1 ? t('addTarget.retention.daysRange') : i18n.plural('addTarget.retention.days', count);
  }

  function issueOf(key: TierKey): string | null {
    return tierIssue(key) ?? (wholeNumber(fields[key]) === null ? t('addTarget.retention.invalid') : null);
  }
</script>

<div class={['f', { short }]} role={label === undefined ? undefined : 'group'} aria-label={label}>
  <span id="{id}-rmode">{t('addTarget.retention.mode')}</span>
  <Segmented fill={!short} name="{id}-rmode" label={t('addTarget.retention.mode')} options={modes} value={fields.retentionMode} onchange={(value: RetentionMode) => onchange({ retentionMode: value })} />
  {#if fields.retentionMode === 'days'}
    <label for="{id}-kdays">{t('addTarget.retention.daysLabel')}</label>
    <div class="stack">
      <input id="{id}-kdays" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={fields.keepDays} aria-invalid={problem !== null || error !== null} aria-describedby="{id}-kdays-hint" oninput={(event) => onchange({ keepDays: event.currentTarget.value })} />
      <span class="hint" id="{id}-kdays-hint">{daysHint(fields.keepDays)}</span>
    </div>
    {#if problem === 'daysRange'}<p class="error">{t('addTarget.retention.daysRange')}</p>{/if}
  {:else}
    <span></span>
    <span class="hint">{t('addTarget.retention.tiersIntro')}</span>
    {#each tiers as tier (tier.key)}
      {const issue = $derived(issueOf(tier.key))}
      <label for="{id}-{tier.suffix}">{t(`addTarget.retention.${tier.text}Label`)}</label>
      <div class="stack">
        {#if tier.key === 'keepDaily'}
          <div class="row">
            <input id="{id}-{tier.suffix}" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={fields[tier.key]} aria-invalid={issue !== null || error !== null} aria-describedby="{id}-{tier.suffix}-hint" oninput={(event) => onchange({ [tier.key]: event.currentTarget.value })} />
            <span class="unit">{t('addTarget.retention.perDayBefore')}</span>
            <input id="{id}-kp" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={fields.keepPerDay} aria-label={t('addTarget.retention.perDayLabel')} aria-invalid={problem === 'perDayRange' || perDayIssue !== null} aria-describedby="{id}-{tier.suffix}-hint" oninput={(event) => onchange({ keepPerDay: event.currentTarget.value })} />
            <span class="unit">{t('addTarget.retention.perDayAfter')}</span>
          </div>
        {:else}
          <input id="{id}-{tier.suffix}" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={fields[tier.key]} aria-invalid={issue !== null || error !== null} aria-describedby="{id}-{tier.suffix}-hint" oninput={(event) => onchange({ [tier.key]: event.currentTarget.value })} />
        {/if}
        <span class="hint" id="{id}-{tier.suffix}-hint">{explain(fields[tier.key], tier.text)}</span>
      </div>
      {#if issue !== null && issue !== t('addTarget.retention.invalid')}<p class="error">{issue}</p>{/if}
      {#if tier.key === 'keepDaily' && (problem === 'perDayRange' || perDayIssue !== null)}<p class="error">{perDayIssue ?? t('addTarget.retention.perDayRange')}</p>{/if}
    {/each}
    {#if problem === 'keepsNothing'}<p class="error">{t('addTarget.retention.keepsNothing')}</p>{/if}
  {/if}
  {#if error !== null}<p class="error">{error}</p>{/if}
</div>
{#if preview}<RetentionPreview {fields} {zone} {schedule} />{/if}
