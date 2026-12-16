<script lang="ts">
  import Segmented from '../Segmented.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { retentionModes, retentionProblem, retentionReach, type RetentionMode, type TierKey } from '../../lib/retention';
  import { issueFor } from '../../lib/setup';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { wholeNumber, type TargetForm } from '../../lib/targetForm';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  const tiers: { key: TierKey; id: string; text: string }[] = [
    { key: 'keepDaily', id: 't-kd', text: 'daily' },
    { key: 'keepWeekly', id: 't-kw', text: 'weekly' },
    { key: 'keepMonthly', id: 't-km', text: 'monthly' },
    { key: 'keepYearly', id: 't-ky', text: 'yearly' }
  ];

  const form = $derived(target.form);
  const modes = $derived(retentionModes.map((mode) => ({ value: mode, label: t(`addTarget.retention.mode.${mode}`) })));
  const problem = $derived(retentionProblem(form));
  const reach = $derived(retentionReach(form));
  const serverIssue = $derived(issueFor(target.issues, 'retention'));

  function explain(form: TargetForm, key: TierKey, text: string): string {
    const value = wholeNumber(form[key]);
    if (value === null) {
      return t('addTarget.retention.invalid');
    }
    return value === 0 ? t('addTarget.retention.none') : i18n.plural(`addTarget.retention.${text}`, value);
  }

  function daysHint(form: TargetForm): string {
    const value = wholeNumber(form.keepDays);
    if (value === null) {
      return t('addTarget.retention.invalid');
    }
    return value < 1 ? t('addTarget.retention.daysRange') : i18n.plural('addTarget.retention.days', value);
  }

  function tierIssue(key: TierKey): string | null {
    return issueFor(target.issues, `retention.${key}`) ?? (wholeNumber(form[key]) === null ? t('addTarget.retention.invalid') : null);
  }

  function reachText(): string {
    if (reach === null) {
      return '';
    }
    if (reach.points === null) {
      return i18n.plural('addTarget.retention.reachDays', reach.count);
    }
    return t('addTarget.retention.reachTiers', { points: i18n.number(reach.points), age: i18n.plural(`addTarget.retention.age.${reach.unit}`, reach.count) });
  }

  function set(patch: Partial<TargetForm>): void {
    target.form = { ...target.form, ...patch };
  }
</script>

<section class="box" aria-label={t('addTarget.retention.label')}>
  <h2>{t('addTarget.retention.title')}<span>{t('addTarget.retention.aside')}</span></h2>
  <p class="msg">{t('addTarget.retention.intro')}</p>
  <div class="f">
    <span id="t-rmode">{t('addTarget.retention.mode')}</span>
    <Segmented fill name="t-rmode" label={t('addTarget.retention.mode')} options={modes} value={form.retentionMode} onchange={(value: RetentionMode) => set({ retentionMode: value })} />
    {#if form.retentionMode === 'days'}
      <label for="t-kdays">{t('addTarget.retention.daysLabel')}</label>
      <div class="stack">
        <input id="t-kdays" type="text" class="mono num" inputmode="numeric" autocomplete="off" value={form.keepDays} aria-invalid={problem !== null} aria-describedby="t-kdays-hint" oninput={(event) => set({ keepDays: event.currentTarget.value })} />
        <span class="hint" id="t-kdays-hint">{daysHint(form)}</span>
      </div>
      {#if problem === 'daysRange'}<p class="error">{t('addTarget.retention.daysRange')}</p>{/if}
    {:else}
      <span></span>
      <span class="hint">{t('addTarget.retention.tiersIntro')}</span>
      {#each tiers as tier (tier.key)}
        {@const issue = tierIssue(tier.key)}
        <label for={tier.id}>{t(`addTarget.retention.${tier.text}Label`)}</label>
        <div class="stack">
          <input id={tier.id} type="text" class="mono num" inputmode="numeric" autocomplete="off" value={form[tier.key]} aria-invalid={issue !== null} aria-describedby="{tier.id}-hint" oninput={(event) => set({ [tier.key]: event.currentTarget.value })} />
          <span class="hint" id="{tier.id}-hint">{explain(form, tier.key, tier.text)}</span>
        </div>
        {#if issue !== null && issue !== t('addTarget.retention.invalid')}<p class="error">{issue}</p>{/if}
      {/each}
      {#if problem === 'keepsNothing'}<p class="error">{t('addTarget.retention.keepsNothing')}</p>{/if}
    {/if}
    {#if serverIssue !== null}<p class="error">{serverIssue}</p>{/if}
  </div>
  {#if reach !== null}<p class="msg sep">{reachText()}</p>{/if}
  <p class="msg sep">{t('addTarget.retention.dependents')}</p>
</section>
