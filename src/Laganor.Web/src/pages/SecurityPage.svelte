<script lang="ts">
  import { onMount, tick } from 'svelte';
  import ActionResult from '../components/ActionResult.svelte';
  import Box from '../components/Box.svelte';
  import MonoText from '../components/MonoText.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { api, session } from '../lib/app.svelte';
  import type { SecondFactorStatus } from '../lib/api/types';
  import { useShell } from '../lib/context';
  import { doneOf, type OutcomeOf } from '../lib/actionResult';
  import { errorOutcome } from '../lib/errors';
  import { formatUtc } from '../lib/format';
  import { t } from '../lib/i18n.svelte';
  import { hrefFor } from '../lib/router.svelte';
  import { firstIssueField, issueFor, issuesFromError, type FieldIssue } from '../lib/setup';

  type Method = 'app' | 'recovery';

  const data = useShell();
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));

  let status = $state<SecondFactorStatus | null>(null);
  let loadError = $state<unknown>(null);
  let currentPassword = $state('');
  let method = $state<Method>('app');
  let code = $state('');
  let busy = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());
  const failure = $derived(outcome !== null && outcome.state === 'failed' ? outcome.title : null);

  const methods = $derived<{ value: Method; label: string }[]>([
    { value: 'app', label: t('security.code') },
    { value: 'recovery', label: t('security.recoveryCode') }
  ]);

  async function load(): Promise<void> {
    try {
      status = (await api.get<SecondFactorStatus>('/auth/second-factor')).data;
    } catch (error) {
      loadError = error;
    }
  }

  async function turnOff(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (busy) {
      return;
    }
    busy = true;
    issues = [];
    resultOf = null;
    try {
      await api.post('/auth/second-factor/disable', method === 'app' ? { currentPassword, code: code.trim() } : { currentPassword, recoveryCode: code.trim() });
      currentPassword = '';
      code = '';
      resultOf = doneOf(() => t('result.switchedOff'), () => t('security.turnedOff'));
      if (session.me !== null) {
        session.me = { ...session.me, user: { ...session.me.user, secondFactorEnabled: false } };
      }
      await load();
    } catch (error) {
      issues = issuesFromError(error, { recoveryCode: 'code' });
      currentPassword = '';
      code = '';
      if (issues.length > 0) {
        await tick();
        const field = firstIssueField(issues, ['currentPassword', 'code']);
        document.getElementById(field === 'code' ? 'sec-code' : 'sec-password')?.focus();
      } else {
        resultOf = errorOutcome(() => t('result.notSwitchedOff'), error, t);
      }
    } finally {
      busy = false;
    }
  }

  onMount(() => {
    void load();
  });
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('security.title') }]}
  title={t('security.title')}
  description={t('security.description')}
  tabsLabel={t('security.sections')}
  tabHref={hrefFor({ name: 'security' })} />

<div class="content measure">
  <Box title={t('security.account')}>
    <dl>
      <dt>{t('signIn.userName')}</dt>
      <dd class="mono">{session.me?.user.userName ?? ''}</dd>
      <dt>{t('wizard.admin.name')}</dt>
      <dd>{session.me?.user.displayName ?? ''}</dd>
      <dt>{t('security.role')}</dt>
      <dd>{session.me === null ? '' : t(`role.${session.me.effectiveRole}`)}</dd>
    </dl>
  </Box>
  <Box title={t('security.authenticator')} status={status === null ? (loadError === null ? 'loading' : 'error') : 'ready'} error={loadError}>
    {#if status !== null}
      <dl>
        <dt>{t('security.state')}</dt>
        <dd>{#if status.enabled && status.enabledUtc}<MonoText template={t('security.on')} values={{ time: formatUtc(status.enabledUtc) }} />{:else}{t('security.off')}{/if}</dd>
        {#if status.enabled}
          <dt>{t('security.recoveryLeft')}</dt>
          <dd class="mono">{status.recoveryCodesRemaining}</dd>
        {/if}
      </dl>
      <p class="msg sep">{t('security.text')}</p>
      {#if !status.enabled}
        <div class="status-panel"><div class="tb"><a class="button-link pri" href={hrefFor({ name: 'authenticator' })}>{t('security.setUp')}</a></div></div>
      {:else}
        <form class="sep" onsubmit={turnOff} novalidate aria-label={t('security.turnOff')}>
          <div class="f">
            <label for="sec-password">{t('security.currentPassword')}</label>
            <input id="sec-password" type="password" autocomplete="current-password" bind:value={currentPassword} disabled={busy} aria-invalid={failure !== null} />
            <span>{t('security.method')}</span>
            <Segmented fill name="sec-method" label={t('security.method')} options={methods} value={method} onchange={(value) => { method = value; code = ''; }} />
            <label for="sec-code">{method === 'app' ? t('security.code') : t('security.recoveryCode')}</label>
            <input id="sec-code" type="text" class="mono" inputmode={method === 'app' ? 'numeric' : 'text'} autocomplete={method === 'app' ? 'one-time-code' : 'off'} bind:value={code} disabled={busy} aria-invalid={issueFor(issues, 'code') !== null} aria-describedby={issueFor(issues, 'code') === null ? undefined : 'sec-code-error'} />
            {#if issueFor(issues, 'code') !== null}<p class="error" id="sec-code-error">{issueFor(issues, 'code')}</p>{/if}
          </div>
          <div class="status-panel">
            <div class="tb"><button type="submit" disabled={busy || currentPassword === '' || code.trim() === ''}>{busy ? t('busy.switchingOff') : t('security.turnOff')}</button></div>
            <ActionResult {outcome} tasks={false} />
          </div>
        </form>
      {/if}
      {#if !status.enabled}<ActionResult {outcome} tasks={false} />{/if}
    {/if}
  </Box>
</div>
