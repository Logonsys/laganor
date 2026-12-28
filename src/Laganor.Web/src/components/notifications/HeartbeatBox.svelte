<script lang="ts">
  import { onDestroy, tick, untrack } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { Heartbeat, HeartbeatSettings } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtc } from '../../lib/format';
  import {
    heartbeatDirty,
    heartbeatFormIssues,
    heartbeatFormOf,
    heartbeatIntervalChoices,
    heartbeatIntervalText,
    heartbeatSettingsOf,
    heartbeatState,
    type HeartbeatForm
  } from '../../lib/heartbeat';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { NotificationsPageState } from '../../lib/notificationsPage.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: NotificationsPageState;
    administrator: boolean;
  }

  let { page, administrator }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const status = $derived(page.heartbeat.data);
  const stored = $derived(page.heartbeatSettings.data);
  const shown = $derived(status === null ? null : heartbeatState(status, kit));

  let form = $state<HeartbeatForm | null>(null);
  let baseVersion = -1;
  let issues = $state<FieldIssue[]>([]);
  let ownIssues = false;
  let language = i18n.language;
  let busy = $state<'save' | 'remove' | null>(null);
  let sending = $state(false);
  let removing = $state(false);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());

  $effect(() => {
    const current = page.heartbeatSettings.data;
    if (current !== null && current.version !== baseVersion) {
      untrack(() => {
        baseVersion = current.version;
        form = heartbeatFormOf(current.value);
        issues = [];
      });
    }
  });

  $effect(() => {
    if (i18n.language !== language) {
      language = i18n.language;
      untrack(() => {
        if (ownIssues && form !== null && status !== null) {
          issues = heartbeatFormIssues(form, status.addressSet, kit);
        }
      });
    }
  });

  onDestroy(() => {
    form = null;
  });

  const dirty = $derived(form !== null && stored !== null && heartbeatDirty(form, stored.value));
  const addressIssue = $derived(issueFor(issues, 'address'));

  function clear(): void {
    resultOf = null;
  }

  async function focusAddress(): Promise<void> {
    await tick();
    document.getElementById('hb-address')?.focus();
  }

  async function save(): Promise<void> {
    if (form === null || stored === null || status === null) {
      return;
    }
    clear();
    issues = heartbeatFormIssues(form, status.addressSet, kit);
    ownIssues = issues.length > 0;
    if (issues.length > 0) {
      await focusAddress();
      return;
    }
    busy = 'save';
    try {
      const address = form.address.trim();
      const next = heartbeatSettingsOf(form);
      await api.put<HeartbeatSettings>('/settings/heartbeat', next, { ifMatch: stored.version });
      if (address !== '') {
        await api.put<Heartbeat>('/system/heartbeat/address', { address });
      }
      resultOf = doneOf(() => t('result.saved'), () => t('heartbeat.done.saved'));
    } catch (error) {
      issues = issuesFromError(error);
      resultOf = issues.length > 0 && issueFor(issues, 'address') !== null ? failedOf(() => t('result.notSaved'), () => t('result.fixFields')) : errorOutcome(() => t('result.notSaved'), error, t);
    } finally {
      await page.loadHeartbeat();
      busy = null;
    }
    if (issueFor(issues, 'address') !== null) {
      await focusAddress();
    }
  }

  function discard(): void {
    if (stored !== null) {
      form = heartbeatFormOf(stored.value);
      issues = [];
      clear();
    }
  }

  async function sendNow(): Promise<void> {
    sending = true;
    clear();
    try {
      const result = (await api.post<Heartbeat>('/system/heartbeat/test')).data;
      if (result.state === 'sent') {
        const host = result.addressHost ?? '';
        resultOf = doneOf(() => t('result.sent'), () => t('heartbeat.done.sent', { host }));
      } else {
        const fix = result.fix ?? null;
        resultOf = failedOf(() => t('result.notSent'), () => heartbeatState(result, kit).text, fix === null ? null : () => fix, result.errorCode ?? null);
      }
    } catch (error) {
      resultOf = errorOutcome(() => t('result.notSent'), error, t);
    } finally {
      await page.loadHeartbeat();
      sending = false;
    }
  }

  async function removeAddress(): Promise<void> {
    busy = 'remove';
    clear();
    try {
      await api.delete('/system/heartbeat/address');
      resultOf = doneOf(() => t('result.removed'), () => t('heartbeat.done.removed'));
      removing = false;
    } catch (error) {
      resultOf = errorOutcome(() => t('result.notRemoved'), error, t);
    } finally {
      await page.loadHeartbeat();
      busy = null;
    }
  }
</script>

<section class="box wide" aria-label={t('heartbeat.title')}>
  <h2>{t('heartbeat.title')}<span>{t('heartbeat.aside')}</span></h2>
  {#if status === null || stored === null || form === null || shown === null}
    <StateMessage status={status === null ? page.heartbeat.status : page.heartbeatSettings.status} error={page.heartbeat.error ?? page.heartbeatSettings.error} />
  {:else}
    <p class="msg">{t('heartbeat.intro')}</p>
    <div class="f sep">
      <span>{t('heartbeat.row.state')}</span>
      <div class="stack">
        <span class={[shown.tone === 'none' ? undefined : `tx-${shown.tone}`, { strong: shown.tone !== 'none' }]}>{shown.text}</span>
        {#if status.state === 'failed' && status.fix != null}<span class="hint">{status.fix}</span>{/if}
      </div>

      <span>{t('heartbeat.row.receiver')}</span>
      <div class="stack">
        <span>{status.addressHost ?? t('heartbeat.receiver.none')}</span>
        <span class="hint">{t('heartbeat.receiver.hint')}</span>
      </div>

      <span>{t('heartbeat.row.lastSent')}</span>
      <div class="stack">
        <span class={{ mono: status.lastSentUtc != null }}>{status.lastSentUtc == null ? t('heartbeat.lastSent.none') : formatUtc(status.lastSentUtc)}</span>
      </div>

      {#if administrator}
        <span>{t('heartbeat.form.enabled')}</span>
        <div class="stack">
          <label class="opt"><input id="hb-enabled" type="checkbox" role="switch" class="sw" bind:checked={form.enabled} disabled={busy !== null} aria-describedby="hb-enabled-hint" /><span class="sr-only">{t('heartbeat.form.enabled')}</span></label>
          <span class="hint" id="hb-enabled-hint">{t('heartbeat.form.enabledHint')}</span>
        </div>

        <label for="hb-address">{t('heartbeat.form.address')}</label>
        <div class="stack">
          <input id="hb-address" type="password" class="narrow" autocomplete="new-password" spellcheck="false" maxlength="2048" bind:value={form.address} disabled={busy !== null} aria-invalid={addressIssue !== null} />
          {#if addressIssue !== null}<span class="error-line">{addressIssue}</span>{:else}<span class="hint">{status.addressSet ? t('heartbeat.form.addressStored') : t('heartbeat.form.addressHint')}</span>{/if}
        </div>

        <label for="hb-interval">{t('heartbeat.form.interval')}</label>
        <div class="stack">
          <select id="hb-interval" class="fit" value={form.intervalMinutes} disabled={busy !== null} onchange={(event) => { if (form !== null) form.intervalMinutes = Number(event.currentTarget.value); }}>
            {#each heartbeatIntervalChoices(form.intervalMinutes) as choice (choice)}<option value={choice}>{heartbeatIntervalText(choice, kit)}</option>{/each}
          </select>
          <span class="hint">{t('heartbeat.form.intervalHint')}</span>
        </div>

        <span>{t('heartbeat.form.withhold')}</span>
        <div class="stack">
          <label class="opt"><input id="hb-withhold" type="checkbox" role="switch" class="sw" bind:checked={form.withholdOnAlarm} disabled={busy !== null} aria-describedby="hb-withhold-hint" /><span class="sr-only">{t('heartbeat.form.withhold')}</span></label>
          <span class="hint" id="hb-withhold-hint">{t('heartbeat.form.withholdHint')}</span>
        </div>

        <span>{t('heartbeat.form.allowHttp')}</span>
        <div class="stack">
          <label class="opt"><input id="hb-http" type="checkbox" role="switch" class="sw" bind:checked={form.allowHttp} disabled={busy !== null} aria-describedby="hb-http-hint" /><span class="sr-only">{t('heartbeat.form.allowHttp')}</span></label>
          <span class="hint" id="hb-http-hint">{t('heartbeat.form.allowHttpHint')}</span>
        </div>

        <span></span>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null || sending || !dirty} onclick={() => void save()}>{busy === 'save' ? t('busy.saving') : t('heartbeat.form.save')}</button>
          <button type="button" disabled={busy !== null || sending || !dirty} onclick={discard}>{t('heartbeat.form.discard')}</button>
          <button type="button" disabled={busy !== null || sending || dirty || !status.addressSet} onclick={() => void sendNow()}>{sending ? t('heartbeat.form.sending') : t('heartbeat.form.sendNow')}</button>
          <button type="button" disabled={busy !== null || sending || !status.addressSet} onclick={() => { removing = true; clear(); }}>{t('heartbeat.form.remove')}</button>
        </div>
      {/if}
    </div>

    {#if removing}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="hb-remove-title">
        <div class="stack">
          <strong id="hb-remove-title">{t('heartbeat.remove.question')}</strong>
          <span>{t('heartbeat.remove.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null} onclick={() => void removeAddress()}>{busy === 'remove' ? t('busy.removing') : t('heartbeat.remove.confirm')}</button>
          <button type="button" disabled={busy !== null} onclick={() => (removing = false)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    <ActionResult {outcome} tasks={false} />
  {/if}
</section>
