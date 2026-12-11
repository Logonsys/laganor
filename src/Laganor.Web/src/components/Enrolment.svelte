<script lang="ts">
  import { onDestroy, onMount, tick } from 'svelte';
  import QrCode from './QrCode.svelte';
  import ActionResult from './ActionResult.svelte';
  import { doneOf, type OutcomeOf } from '../lib/actionResult';
  import { api, session } from '../lib/app.svelte';
  import type { RecoveryCodes, SecondFactorEnrolment, SecondFactorStatus } from '../lib/api/types';
  import { saveText } from '../lib/download';
  import { describeError, errorOutcome } from '../lib/errors';
  import { formatUtc } from '../lib/format';
  import { t } from '../lib/i18n.svelte';
  import { downloadName, groupText, issueFor, issuesFromError, otpauthUri, type FieldIssue } from '../lib/setup';

  interface Props {
    hostName: string;
    doneHref: string | null;
    ondone?: () => void;
  }

  let { hostName, doneHref, ondone }: Props = $props();

  let enrolment = $state<SecondFactorEnrolment | null>(null);
  let already = $state(false);
  let code = $state('');
  let codes = $state<string[] | null>(null);
  let busy = $state(false);
  let failure = $state<string | null>(null);
  let confirmOf = $state<OutcomeOf | null>(null);
  const confirmOutcome = $derived(confirmOf === null ? null : confirmOf());
  let issues = $state<FieldIssue[]>([]);
  let printing = $state(false);
  let printedUtc = $state(new Date());
  let codeInput = $state<HTMLInputElement | null>(null);

  async function start(): Promise<void> {
    busy = true;
    failure = null;
    try {
      const status = (await api.get<SecondFactorStatus>('/auth/second-factor')).data;
      if (status.enabled) {
        already = true;
        return;
      }
      enrolment = (await api.post<SecondFactorEnrolment>('/auth/second-factor/enrolment')).data;
    } catch (error) {
      failure = describeError(error, t).title;
    } finally {
      busy = false;
    }
  }

  async function confirm(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (busy) {
      return;
    }
    busy = true;
    confirmOf = null;
    issues = [];
    try {
      codes = (await api.post<RecoveryCodes>('/auth/second-factor/enrolment/confirm', { code: code.trim() })).data.codes;
      enrolment = null;
      code = '';
      confirmOf = doneOf(() => t('result.switchedOn'), () => t('authenticator.confirmed'));
      if (session.me !== null) {
        session.me = { ...session.me, user: { ...session.me.user, secondFactorEnabled: true } };
      }
    } catch (error) {
      issues = issuesFromError(error);
      code = '';
      if (issues.length > 0) {
        await tick();
        codeInput?.focus();
      } else {
        confirmOf = errorOutcome(() => t('authenticator.notConfirmed'), error, t);
      }
    } finally {
      busy = false;
    }
  }

  function download(): void {
    if (codes !== null) {
      saveText(downloadName('laganor-recovery-codes', 'txt'), `${t('authenticator.printTitle')}\n${session.me?.user.userName ?? ''}@${hostName}\n\n${codes.join('\n')}\n`, 'text/plain');
    }
  }

  async function print(): Promise<void> {
    printedUtc = new Date();
    printing = true;
    await tick();
    window.print();
  }

  onMount(() => {
    void start();
  });

  onDestroy(() => {
    enrolment = null;
    codes = null;
    code = '';
  });
</script>

<svelte:window onafterprint={() => (printing = false)} />

<section class="box wide" aria-label={t('authenticator.box')}>
  <h2>{t('authenticator.box')}</h2>
  {#if already}
    <p class="msg" role="status">{t('authenticator.already')}{#if doneHref !== null} <a href={doneHref}>{t('security.title')}</a>{/if}</p>
  {:else}
    <dl class="enrol">
      <dt>{t('authenticator.scan')}</dt>
      <dd>
        {#if enrolment !== null}
          <div class="enrol-scan">
            <QrCode value={otpauthUri(enrolment)} label={t('authenticator.qr')} level="M" />
            <div class="stack">
              <span>{t('authenticator.scanText')}</span>
              <span class="mono secret">{groupText(enrolment.secret)}</span>
            </div>
          </div>
        {:else if codes !== null}
          <span class="hint">{t('wizard.state.done')}</span>
        {:else}
          <span class="hint">{t('state.loading')}</span>
        {/if}
      </dd>
      <dt><label for="enrol-code">{t('authenticator.enter')}</label><span class="sr-only">{t('authenticator.code')}</span></dt>
      <dd>
        {#if codes === null}
          <form class="row" onsubmit={confirm} novalidate>
            <input id="enrol-code" type="text" class="mono code-input" inputmode="numeric" autocomplete="one-time-code" maxlength="7" spellcheck="false" bind:value={code} bind:this={codeInput} disabled={enrolment === null || busy} aria-invalid={issueFor(issues, 'code') !== null} aria-describedby={issueFor(issues, 'code') === null ? undefined : 'enrol-code-error'} />
            <div class="tb"><button type="submit" class="pri" disabled={enrolment === null || busy || code.trim() === ''}>{busy && enrolment !== null ? t('busy.checking') : t('authenticator.confirm')}</button></div>
          </form>
          {#if issueFor(issues, 'code') !== null}<p class="inline-error" id="enrol-code-error" role="alert">{issueFor(issues, 'code')}</p>{/if}
        {:else if confirmOutcome === null}
          <span class="hint">{t('wizard.state.done')}</span>
        {/if}
        <ActionResult outcome={confirmOutcome} tasks={false} />
      </dd>
      <dt>{t('authenticator.keep')}</dt>
      <dd>
        {#if codes !== null}
          <div class="stack">
            <span>{t('authenticator.keepText')}</span>
            <ol class="codes mono">{#each codes as item (item)}<li>{item}</li>{/each}</ol>
            <div class="tb">
              <button type="button" onclick={download}>{t('authenticator.download')}</button>
              <button type="button" onclick={() => void print()}>{t('authenticator.print')}</button>
              {#if ondone !== undefined}<button type="button" class="pri" onclick={ondone}>{t('authenticator.continue')}</button>{:else if doneHref !== null}<a class="button-link" href={doneHref}>{t('authenticator.done')}</a>{/if}
            </div>
          </div>
        {:else}
          <span class="hint">{t('authenticator.after')}</span>
        {/if}
      </dd>
    </dl>
  {/if}
  {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
</section>

{#if printing && codes !== null}
  <section class="print-sheet" aria-hidden="true">
    <h1>{t('authenticator.printTitle')}</h1>
    <p>{t('authenticator.printFor', { user: session.me?.user.userName ?? '', host: hostName, time: formatUtc(printedUtc) })}</p>
    <ol class="codes mono">{#each codes as item (item)}<li>{item}</li>{/each}</ol>
    <p>{t('authenticator.keepText')}</p>
  </section>
{/if}
