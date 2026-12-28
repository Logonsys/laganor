<script lang="ts">
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { retentionWaitsForLock, wholeNumber } from '../../lib/targetForm';
  import Segmented from '../Segmented.svelte';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  const form = $derived(target.form);
  const protection = $derived(target.kind?.description.protection ?? null);
  const supported = $derived(protection !== null && protection.kind !== 'none');
  const facts = $derived(target.protection);
  const lockDays = $derived(wholeNumber(form.lockDays));
  const dayChoices = $derived.by(() => {
    const suggested = protection?.suggestedDays ?? [];
    const current = lockDays;
    return current !== null && !suggested.includes(current) ? [...suggested, current] : suggested;
  });
  const daysIssue = $derived(issueFor(target.issues, protection?.daysSetting ?? '') ?? (form.lockOn ? target.diagnosticFor(protection?.daysSetting ?? '') : null));

  function daysLabel(days: number): string {
    return days % 365 === 0 ? i18n.plural('addTarget.protection.years', days / 365) : i18n.plural('addTarget.protection.days', days);
  }

  function update(patch: Partial<typeof form>): void {
    target.form = { ...target.form, ...patch };
  }

  const bucketText = $derived.by(() => {
    if (!supported) {
      return null;
    }
    if (facts === null) {
      return t('addTarget.protection.factsUnknown');
    }
    if (facts.diagnostic != null) {
      return facts.diagnostic.message;
    }
    if (protection?.kind === 'immutability-policy') {
      const parts = [
        t(facts.lockEnabled ? 'addTarget.protection.azure.lockOn' : 'addTarget.protection.azure.lockOff'),
        t(facts.containerPolicy ? 'addTarget.protection.azure.policyOn' : 'addTarget.protection.azure.policyOff'),
        t(facts.legalHold ? 'addTarget.protection.azure.holdOn' : 'addTarget.protection.azure.holdOff')
      ];
      return parts.join(' ');
    }
    const versioning = t(`addTarget.protection.versioning.${facts.versioning}`);
    const lock = facts.lockEnabled == null ? t('addTarget.protection.lockUnknown') : facts.lockEnabled ? t('addTarget.protection.lockOn') : t('addTarget.protection.lockOff');
    const retention =
      facts.defaultRetentionDays == null
        ? t('addTarget.protection.noDefaultRetention')
        : t('addTarget.protection.defaultRetention', { mode: t(`addTarget.protection.mode.${facts.defaultRetentionMode ?? 'governance'}`), days: daysLabel(facts.defaultRetentionDays) });
    return `${versioning} ${lock}${facts.lockEnabled ? `; ${retention}` : ''}.`;
  });

  const effectText = $derived.by(() => {
    if (!supported || !form.lockOn) {
      return t('addTarget.protection.effectNone');
    }
    if (lockDays === null) {
      return t('addTarget.protection.effectUnknown');
    }
    return retentionWaitsForLock(form) ? t('addTarget.protection.effectWaits', { days: daysLabel(lockDays) }) : t('addTarget.protection.effectFits', { days: daysLabel(lockDays) });
  });
</script>

<section class="box" aria-label={t('addTarget.protection.label')}>
  <h2>{t('addTarget.protection.title')}</h2>
  {#if target.kind === null}
    <p class="msg">{t('addTarget.connection.chooseKind')}</p>
  {:else if supported && protection !== null}
    <p class="msg">{t('addTarget.protection.text')}</p>
    <div class="swl sep">
      <label><span>{protection.label ?? t('addTarget.protection.lock')}</span><input type="checkbox" role="switch" class="sw" checked={form.lockOn} onchange={(event) => update({ lockOn: event.currentTarget.checked })} /></label>
    </div>
    {#if form.lockOn}
      <div class="f sep">
        <span id="t-mode-label">{t('addTarget.protection.mode')}</span>
        <Segmented fill name="t-mode" label={t('addTarget.protection.mode')} options={protection.modes.map((mode) => ({ value: mode.value, label: mode.label }))} value={form.lockMode} onchange={(value: string) => update({ lockMode: value })} />
        <label for="t-days">{t('addTarget.protection.lockedFor')}</label>
        <select id="t-days" class="narrow" value={form.lockDays} aria-invalid={daysIssue !== null} onchange={(event) => update({ lockDays: event.currentTarget.value })}>
          {#each dayChoices as days (days)}<option value={String(days)}>{daysLabel(days)}</option>{/each}
        </select>
        {#if daysIssue !== null}<p class="error">{daysIssue}</p>{/if}
      </div>
      {const mode = $derived(protection.modes.find((item) => item.value === form.lockMode))}
      {#if mode?.hint}<p class="msg sep">{mode.hint}</p>{/if}
    {/if}
    <dl class="sep">
      <dt>{t(protection.kind === 'immutability-policy' ? 'addTarget.protection.container' : 'addTarget.protection.bucket')}</dt>
      <dd>{bucketText}</dd>
      <dt>{t('addTarget.protection.effect')}</dt>
      <dd>{effectText}</dd>
      <dt>{t('addTarget.protection.storageUsed')}</dt>
      <dd>{form.lockOn ? t('addTarget.protection.storageUsedLocked') : t('addTarget.protection.storageUsedUnlocked')}</dd>
    </dl>
  {:else}
    <p class="msg">{protection?.text ?? t('addTarget.protection.noLockText')}</p>
    <dl class="sep">
      <dt>{t('addTarget.protection.lock')}</dt>
      <dd>{t('addTarget.protection.noLock')}</dd>
      <dt>{t('addTarget.protection.instead')}</dt>
      <dd>{protection?.alternative ?? t('addTarget.protection.insteadGeneric')}</dd>
      <dt>{t('addTarget.protection.effect')}</dt>
      <dd>{t('addTarget.protection.effectNone')}</dd>
    </dl>
  {/if}
</section>
