<script lang="ts">
  import { untrack } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { MailServer, MailServerSettings, NotificationDelivery } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { mailServerDirty, mailServerFormIssues, mailServerFormOf, mailServerIssues, mailServerSettingsOf, securityModes, type MailServerForm } from '../../lib/mailServer';
  import { deliveryReason } from '../../lib/notifications';
  import type { NotificationsPageState } from '../../lib/notificationsPage.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import ActionResult from '../ActionResult.svelte';
  import Segmented from '../Segmented.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: NotificationsPageState;
    administrator: boolean;
  }

  let { page, administrator }: Props = $props();

  const status = $derived(page.mailServer.data);
  const stored = $derived(page.mailServerSettings.data);

  let form = $state<MailServerForm | null>(null);
  let testTo = $state('');
  let baseVersion = -1;
  let issues = $state<FieldIssue[]>([]);
  let busy = $state<'save' | 'test' | 'remove' | null>(null);
  let resultOf = $state<OutcomeOf | null>(null);
  let removing = $state(false);
  const outcome = $derived(resultOf === null ? null : resultOf());
  const dirty = $derived(form !== null && stored !== null && mailServerDirty(form, stored.value));
  const securityOptions = $derived(securityModes.map((mode) => ({ value: mode, label: t(`notify.choice.email.security.${mode}`) })));

  $effect(() => {
    const current = page.mailServerSettings.data;
    if (current !== null && current.version !== baseVersion) {
      untrack(() => {
        baseVersion = current.version;
        form = mailServerFormOf(current.value);
        issues = [];
      });
    }
  });

  async function reload(): Promise<void> {
    await Promise.all([page.loadMailServer(), page.loadOptions()]);
  }

  async function save(): Promise<void> {
    if (form === null || stored === null) {
      return;
    }
    resultOf = null;
    issues = mailServerFormIssues(form, t);
    if (issues.length > 0) {
      return;
    }
    busy = 'save';
    try {
      await api.put<MailServerSettings>('/settings/mailServer', mailServerSettingsOf(form), { ifMatch: stored.version });
      if (form.password !== '') {
        await api.put<MailServer>('/system/mail-server/password', { password: form.password });
      }
      resultOf = doneOf(() => t('result.saved'), () => t('mailServer.done.saved'));
    } catch (error) {
      issues = mailServerIssues(issuesFromError(error));
      resultOf = issues.length > 0 ? failedOf(() => t('result.notSaved'), () => t('result.fixFields')) : errorOutcome(() => t('result.notSaved'), error, t);
    } finally {
      await reload();
      busy = null;
    }
  }

  function discard(): void {
    if (stored !== null) {
      form = mailServerFormOf(stored.value);
      issues = [];
      resultOf = null;
    }
  }

  async function sendTest(): Promise<void> {
    resultOf = null;
    issues = testTo.trim() === '' ? [{ field: 'testTo', text: t('notify.form.required') }] : [];
    if (issues.length > 0) {
      return;
    }
    busy = 'test';
    try {
      const delivery = (await api.post<NotificationDelivery>('/system/mail-server/test', { to: testTo.trim() })).data;
      const to = testTo.trim();
      resultOf = delivery.outcome === 'delivered' ? doneOf(() => t('result.sent'), () => t('mailServer.done.sent', { to })) : failedOf(() => t('result.notSent'), () => deliveryReason(delivery), null, delivery.errorCode ?? null);
    } catch (error) {
      issues = mailServerIssues(issuesFromError(error));
      resultOf = errorOutcome(() => t('result.notSent'), error, t);
    } finally {
      busy = null;
    }
  }

  async function removePassword(): Promise<void> {
    resultOf = null;
    busy = 'remove';
    removing = false;
    try {
      await api.delete('/system/mail-server/password');
      resultOf = doneOf(() => t('result.removed'), () => t('mailServer.done.removed'));
    } catch (error) {
      resultOf = errorOutcome(() => t('result.notRemoved'), error, t);
    } finally {
      await reload();
      busy = null;
    }
  }
</script>

<section class="box wide" aria-label={t('mailServer.title')}>
  <h2>{t('mailServer.title')}<span>{status === null ? '' : status.configured ? t('mailServer.state.set') : t('mailServer.state.notSet')}</span></h2>
  {#if status === null || stored === null || form === null}
    <StateMessage status={status === null ? page.mailServer.status : page.mailServerSettings.status} error={page.mailServer.error ?? page.mailServerSettings.error} />
  {:else}
    <p class="msg">{t('mailServer.intro')}</p>
    {#if !administrator}
      <div class="f sep">
        <span>{t('notify.field.email.host')}</span>
        <span class={{ mono: stored.value.host != null }}>{stored.value.host == null ? t('mailServer.state.notSet') : `${stored.value.host}:${i18n.number(stored.value.port ?? 587)}`}</span>
        <span>{t('notify.field.email.from')}</span>
        <span class={{ mono: stored.value.from != null }}>{stored.value.from ?? t('mailServer.state.notSet')}</span>
      </div>
    {:else}
      <div class="f sep">
        <label for="ms-host">{t('notify.field.email.host')}</label>
        <div class="stack">
          <div class="row nowrap">
            <input id="ms-host" type="text" class="mono grow" autocomplete="off" spellcheck="false" maxlength="255" bind:value={form.host} disabled={busy !== null} aria-invalid={issueFor(issues, 'host') !== null} />
            <label class="inline-label">{t('notify.field.email.port')}<input id="ms-port" type="text" class="mono port" inputmode="numeric" maxlength="5" autocomplete="off" bind:value={form.port} disabled={busy !== null} aria-invalid={issueFor(issues, 'port') !== null} /></label>
          </div>
          {#if issueFor(issues, 'host') !== null}<span class="error-line">{issueFor(issues, 'host')}</span>{:else if issueFor(issues, 'port') !== null}<span class="error-line">{issueFor(issues, 'port')}</span>{:else}<span class="hint">{t('mailServer.form.hostHint')}</span>{/if}
        </div>

        <span id="ms-security">{t('notify.field.email.security')}</span>
        <div class="stack">
          <Segmented name="ms-security" label={t('notify.field.email.security')} options={securityOptions} value={form.security} disabled={busy !== null} onchange={(value: string) => { if (form !== null) form.security = value; }} />
          {#if issueFor(issues, 'security') !== null}<span class="error-line">{issueFor(issues, 'security')}</span>{/if}
        </div>

        <label for="ms-user">{t('notify.field.email.user')}</label>
        <div class="stack">
          <input id="ms-user" type="text" class="narrow" autocomplete="off" spellcheck="false" maxlength="320" bind:value={form.user} disabled={busy !== null} />
          <span class="hint">{t('mailServer.form.userHint')}</span>
        </div>

        <label for="ms-password">{t('notify.field.email.password')}</label>
        <div class="stack">
          <input id="ms-password" type="password" class="narrow" autocomplete="new-password" spellcheck="false" maxlength="320" bind:value={form.password} disabled={busy !== null} />
          <span class="hint">{status.passwordSet ? t('notify.form.secretStored') : t('addTarget.connection.secretHint')}</span>
        </div>

        <label for="ms-from">{t('notify.field.email.from')}</label>
        <div class="stack">
          <input id="ms-from" type="text" class="narrow" autocomplete="off" spellcheck="false" maxlength="320" bind:value={form.from} disabled={busy !== null} aria-invalid={issueFor(issues, 'from') !== null} />
          {#if issueFor(issues, 'from') !== null}<span class="error-line">{issueFor(issues, 'from')}</span>{:else}<span class="hint">{t('mailServer.form.fromHint')}</span>{/if}
        </div>

        <span></span>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null || !dirty} onclick={() => void save()}>{busy === 'save' ? t('busy.saving') : t('mailServer.form.save')}</button>
          <button type="button" disabled={busy !== null || !dirty} onclick={discard}>{t('mailServer.form.discard')}</button>
          <button type="button" disabled={busy !== null || removing || !status.passwordSet} onclick={() => { removing = true; resultOf = null; }}>{busy === 'remove' ? t('busy.removing') : t('mailServer.form.removePassword')}</button>
        </div>

        <label for="ms-test">{t('mailServer.form.testTo')}</label>
        <div class="stack">
          <div class="row nowrap">
            <input id="ms-test" type="text" class="narrow" autocomplete="off" spellcheck="false" maxlength="320" bind:value={testTo} disabled={busy !== null || !status.configured || dirty} aria-invalid={issueFor(issues, 'testTo') !== null || issueFor(issues, 'to') !== null} />
            <div class="tb">
              <button type="button" disabled={busy !== null || !status.configured || dirty} onclick={() => void sendTest()}>{busy === 'test' ? t('mailServer.form.sending') : t('mailServer.form.sendTest')}</button>
            </div>
          </div>
          {#if issueFor(issues, 'testTo') !== null || issueFor(issues, 'to') !== null}<span class="error-line">{issueFor(issues, 'testTo') ?? issueFor(issues, 'to')}</span>{:else}<span class="hint">{status.configured ? t('mailServer.form.testHint') : t('mailServer.form.testFirst')}</span>{/if}
        </div>
      </div>
    {/if}
    {#if removing}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="ms-remove-title">
        <div class="stack">
          <strong id="ms-remove-title">{t('mailServer.remove.question')}</strong>
          <span>{t('mailServer.remove.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null} onclick={() => void removePassword()}>{t('mailServer.remove.confirm')}</button>
          <button type="button" disabled={busy !== null} onclick={() => (removing = false)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    <ActionResult {outcome} tasks={false} />
  {/if}
</section>
