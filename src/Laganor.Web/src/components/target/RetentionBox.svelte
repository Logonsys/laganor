<script lang="ts">
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { wholeNumber, type TargetForm } from '../../lib/targetForm';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  type Tier = 'keepDaily' | 'keepWeekly' | 'keepMonthly' | 'keepYearly';

  const tiers: { key: Tier; id: string; text: string }[] = [
    { key: 'keepDaily', id: 't-kd', text: 'daily' },
    { key: 'keepWeekly', id: 't-kw', text: 'weekly' },
    { key: 'keepMonthly', id: 't-km', text: 'monthly' },
    { key: 'keepYearly', id: 't-ky', text: 'yearly' }
  ];

  const form = $derived(target.form);
  const keepsNothing = $derived(tiers.every((tier) => (wholeNumber(form[tier.key]) ?? 0) === 0));

  function explain(form: TargetForm, key: Tier, text: string): string {
    const value = wholeNumber(form[key]);
    if (value === null) {
      return t('addTarget.retention.invalid');
    }
    return value === 0 ? t('addTarget.retention.none') : i18n.plural(`addTarget.retention.${text}`, value);
  }

  function issue(key: Tier): string | null {
    return issueFor(target.issues, `retention.${key}`) ?? (wholeNumber(form[key]) === null ? t('addTarget.retention.invalid') : null);
  }
</script>

<section class="box" aria-label={t('addTarget.retention.label')}>
  <h2>{t('addTarget.retention.title')}<span>{t('addTarget.retention.aside')}</span></h2>
  <div class="f">
    {#each tiers as tier (tier.key)}
      {@const problem = issue(tier.key)}
      <label for={tier.id}>{t(`addTarget.retention.${tier.text}Label`)}</label>
      <div class="stack">
        <input id={tier.id} type="text" class="mono num" inputmode="numeric" autocomplete="off" value={form[tier.key]} aria-invalid={problem !== null} aria-describedby="{tier.id}-hint" oninput={(event) => (target.form = { ...target.form, [tier.key]: event.currentTarget.value })} />
        <span class="hint" id="{tier.id}-hint">{explain(form, tier.key, tier.text)}</span>
      </div>
      {#if problem !== null && problem !== t('addTarget.retention.invalid')}<p class="error">{problem}</p>{/if}
    {/each}
    {#if keepsNothing || issueFor(target.issues, 'retention') !== null}<p class="error">{issueFor(target.issues, 'retention') ?? t('addTarget.retention.keepsNothing')}</p>{/if}
  </div>
  <p class="msg sep">{t('addTarget.retention.dependents')}</p>
</section>
