<script lang="ts">
  import { useShell } from '../../lib/context';
  import { t } from '../../lib/i18n.svelte';
  import { restoreRecipients } from '../../lib/notifications';
  import type { RestorePageState } from '../../lib/restorePage.svelte';

  interface Props {
    page: RestorePageState;
    locked: boolean;
  }

  let { page, locked }: Props = $props();

  const capabilities = $derived(page.options.data?.capabilities ?? null);
  const form = $derived(page.form);
  const checkName = $derived(capabilities?.consistencyCheckName ?? null);
  const data = useShell();
  const recipients = $derived(data.notificationChannels.data === null ? null : restoreRecipients(data.notificationChannels.data, page.sourceId));
</script>

<section class="box" aria-label={t('restore.options.title')}>
  <h2>{t('restore.options.title')}</h2>
  <fieldset class="plain" disabled={locked}>
    <legend class="sr-only">{t('restore.options.title')}</legend>
    <div class="swl">
      {#if capabilities?.consistencyCheck}
        <label>
          <span class="stack">
            <span>{checkName === null ? t('restore.options.check') : t('restore.options.checkNamed', { name: checkName })}</span>
            {#if form.leaveRestoring}<span class="hint">{t('restore.options.checkNotWhileRestoring')}</span>{:else if form.check}<span class="hint">{t('restore.options.checkHint')}</span>{/if}
          </span>
          <input type="checkbox" role="switch" class="sw" checked={form.check} disabled={form.leaveRestoring} onchange={(event) => page.update({ check: event.currentTarget.checked })} />
        </label>
      {:else}
        <div class="swrow">
          <span class="stack"><span>{t('restore.options.check')}</span><span class="hint">{t('restore.options.notAvailable', { reason: capabilities?.consistencyCheckReason?.message ?? '' })}</span></span>
        </div>
      {/if}
      {#if capabilities?.leaveRestoring}
        <label>
          <span class="stack">
            <span>{t('restore.options.leaveRestoring')}</span>
            {#if form.leaveRestoring}<span class="hint">{t('restore.options.leaveRestoringHint')}</span>{/if}
          </span>
          <input type="checkbox" role="switch" class="sw" checked={form.leaveRestoring} onchange={(event) => page.update({ leaveRestoring: event.currentTarget.checked })} />
        </label>
      {:else}
        <div class="swrow">
          <span class="stack"><span>{t('restore.options.leaveRestoring')}</span><span class="hint">{t('restore.options.notAvailable', { reason: capabilities?.leaveRestoringReason?.message ?? '' })}</span></span>
        </div>
      {/if}
      <label>
        <span class="stack">
          <span>{t('restore.options.drill')}</span>
          {#if form.mode === 'replace'}
            <span class="hint">{t('restore.options.drillNewOnly')}</span>
          {:else if form.leaveRestoring}
            <span class="hint">{t('restore.options.drillNotWhileRestoring')}</span>
          {:else if form.drill}
            <span class="hint">{form.check ? t('restore.options.drillHintCheck') : t('restore.options.drillHint')}</span>
          {/if}
        </span>
        <input type="checkbox" role="switch" class="sw" checked={form.drill} disabled={form.mode === 'replace' || form.leaveRestoring} onchange={(event) => page.update({ drill: event.currentTarget.checked })} />
      </label>
      <label>
        <span class="stack">
          <span>{t('restore.options.notify')}</span>
          {#if recipients === null}
            <span class="hint">{t('state.loading')}</span>
          {:else if recipients.length === 0}
            <span class="hint">{t('restore.options.notifyNobody')}</span>
          {:else if form.notify}
            <span class="hint">{t('restore.options.notifyHint', { channels: recipients.map((channel) => channel.name).join(', ') })}</span>
          {:else}
            <span class="hint">{t('restore.options.notifyOff')}</span>
          {/if}
        </span>
        <input type="checkbox" role="switch" class="sw" checked={form.notify && recipients !== null && recipients.length > 0} disabled={recipients === null || recipients.length === 0} onchange={(event) => page.update({ notify: event.currentTarget.checked })} />
      </label>
    </div>
  </fieldset>
</section>
