<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import { flashOn } from '../../lib/flash.svelte';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { rotationChoices, shortKeyId, tinyKeyId, withCurrent } from '../../lib/keys';
  import type { KeysPageState } from '../../lib/keysPage.svelte';
  import { hrefFor, router } from '../../lib/router.svelte';
  import MonoText from '../MonoText.svelte';

  interface Props {
    page: KeysPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const settings = $derived(page.settings.data?.value ?? null);
  const rotation = $derived(page.summary.data?.rotation ?? null);
  const active = $derived(page.active);
  const interval = $derived(settings?.rotationIntervalMonths ?? 12);
  const enabled = $derived(settings?.rotationEnabled ?? false);

  let busy = $state(false);
  let failureOf = $state<OutcomeOf | null>(null);
  const failure = $derived(failureOf === null ? null : failureOf());
  const settingsOutcome = $derived(page.settingsResult?.box === 'rotation' ? page.settingsResult.outcomeOf() : null);

  async function rotate(): Promise<void> {
    busy = true;
    failureOf = null;
    const previous = active?.id ?? null;
    try {
      const created = (await api.post<{ id: string }>('/keys/rotate')).data;
      page.panel = null;
      const key = shortKeyId(created.id);
      const before = previous === null ? null : tinyKeyId(previous);
      await onchanged();
      const href = hrefFor({ name: 'key', id: created.id });
      flashOn(href, doneOf(() => t('keys.rotation.doneTitle'), () => (before === null ? t('keys.rotation.doneFirst', { key }) : t('keys.rotation.done', { key, previous: before }))));
      router.navigate(href);
    } catch (error) {
      failureOf = errorOutcome(() => t('keys.rotation.notDone'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<section class="box" aria-label={t('keys.rotation.title')}>
  <h2>{t('keys.rotation.title')}</h2>
  <div class="swl">
    <label>
      <span class="stack">
        <span>{t('keys.rotation.schedule')}</span>
        <span class="hint">{t('keys.rotation.scheduleHint')}</span>
      </span>
      <input type="checkbox" role="switch" class="sw" checked={enabled} disabled={settings === null || page.saving} onchange={(event) => { const on = event.currentTarget.checked; void page.saveSettings({ rotationEnabled: on }, 'rotation', () => t(on ? 'keys.rotation.on' : 'keys.rotation.off')); }} />
    </label>
  </div>
  <div class="f sep">
    <label for="k-every">{t('keys.rotation.every')}</label>
    <div class="stack">
      <select id="k-every" class="fit" value={interval} disabled={settings === null || page.saving} onchange={(event) => { const months = Number(event.currentTarget.value); void page.saveSettings({ rotationIntervalMonths: months }, 'rotation', () => i18n.plural('keys.rotation.savedInterval', months)); }}>
        {#each withCurrent(rotationChoices, interval) as choice (choice)}<option value={choice}>{i18n.plural('keys.months', choice)}</option>{/each}
      </select>
      <span class="hint">{enabled ? t('keys.rotation.everyHint') : t('keys.rotation.everyOff')}</span>
    </div>
    <span>{t('keys.rotation.next')}</span>
    <div class="stack">
      {#if enabled && rotation?.nextUtc != null}
        <span class="value mono">{formatUtcMinute(rotation.nextUtc)}</span>
        <span class="hint">{t('keys.rotation.nextHint')}</span>
      {:else if enabled}
        <span class="value">{t('keys.rotation.nextNoKey')}</span>
      {:else}
        <span class="value">{t('keys.rotation.nextOff')}</span>
      {/if}
    </div>
  </div>
  <ActionResult outcome={settingsOutcome} tasks={false} />
  <dl class="terms sep">
    <dt>{t('keys.rotation.newBackups')}</dt><dd>{t('keys.rotation.newBackupsText')}</dd>
    <dt>{t('keys.rotation.existing')}</dt><dd>{t('keys.rotation.existingText')}</dd>
    <dt>{t('keys.rotation.oldKey')}</dt><dd>{t('keys.rotation.oldKeyText')}</dd>
    <dt>{t('keys.rotation.after')}</dt><dd>{t('keys.rotation.afterText')}</dd>
  </dl>
  {#if page.panel === 'rotate'}
    <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="k-rotate-title">
      <div class="stack">
        <strong id="k-rotate-title">{t('keys.rotation.question')}</strong>
        {#if active !== null}<span><MonoText template={t('keys.rotation.consequence')} values={{ key: tinyKeyId(active.id) }} /></span>{/if}
        <span>{t('keys.rotation.cannotUndo')}</span>
      </div>
      <div class="tb">
        <button type="button" class="pri" id="k-rotate-confirm" disabled={busy} onclick={() => void rotate()}>{busy ? t('keys.rotation.rotating') : t('keys.rotation.confirm')}</button>
        <button type="button" disabled={busy} onclick={() => (page.panel = null)}>{t('keys.rotation.keep')}</button>
      </div>
    </div>
    <ActionResult outcome={failure} tasks={false} />
  {/if}
  <div class="status-panel">
    <div class="tb"><button type="button" disabled={busy || active === null} aria-expanded={page.panel === 'rotate'} onclick={() => { page.panel = 'rotate'; failureOf = null; }}>{t('keys.rotation.now')}</button></div>
  </div>
</section>
