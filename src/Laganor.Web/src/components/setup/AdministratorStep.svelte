<script lang="ts">
  import { tick } from 'svelte';
  import { ApiError } from '../../lib/api/client';
  import { api, applyUserLanguage, session } from '../../lib/app.svelte';
  import { signInHref } from '../../lib/router.svelte';
  import type { Me, PasswordCheck, SetupProgress, SignInResponse } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { firstIssueField, issueFor, issuesFromError, leakState, minimumPasswordLength, passwordLength, passwordText, validateAdministrator, type FieldIssue } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';

  interface Props {
    wizard: WizardState;
    oncreated: () => Promise<void>;
  }

  let { wizard, oncreated }: Props = $props();

  let userName = $state('admin');
  let displayName = $state('');
  let password = $state('');
  let passwordAgain = $state('');
  let authenticator = $state(true);
  let check = $state<PasswordCheck | null>(null);
  let checking = $state(false);
  let busy = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let failure = $state<string | null>(null);
  let sequence = 0;
  let lastChecked = '';
  let timer: ReturnType<typeof setTimeout> | null = null;

  const done = $derived(wizard.progress !== null);
  const boxState = $derived(wizard.stepState(2));
  const tokenAccepted = $derived(wizard.tokenState === 'accepted');
  const leak = $derived(leakState(password, check, checking, tokenAccepted));
  const policy = $derived(done ? t('wizard.admin.created') : passwordText(password, leak, t, (key, count) => i18n.plural(key, count)));
  const authenticatorValue = $derived(done ? (wizard.progress?.authenticatorRequested ?? false) : authenticator);
  const order = ['token', 'userName', 'displayName', 'password', 'passwordAgain'];
  const inputIds: Record<string, string> = { token: 'w-tok', userName: 'w-user', displayName: 'w-name', password: 'w-pw', passwordAgain: 'w-pw2' };

  function schedulePasswordCheck(): void {
    check = null;
    if (timer !== null) {
      clearTimeout(timer);
    }
    if (passwordLength(password) < minimumPasswordLength || !tokenAccepted) {
      checking = false;
      return;
    }
    checking = true;
    timer = setTimeout(() => void runPasswordCheck(), 400);
  }

  async function runPasswordCheck(): Promise<void> {
    const current = ++sequence;
    const candidate = password;
    lastChecked = candidate;
    try {
      const result = (await api.post<PasswordCheck>('/setup/password-check', { token: wizard.token.trim(), userName, password: candidate })).data;
      if (current === sequence && candidate === password) {
        check = result;
      }
    } catch {
      if (current === sequence) {
        check = null;
      }
    } finally {
      if (current === sequence) {
        checking = false;
      }
    }
  }

  $effect(() => {
    if (tokenAccepted && password !== '' && password !== lastChecked && check === null && !checking && passwordLength(password) >= minimumPasswordLength) {
      schedulePasswordCheck();
    }
  });

  async function focusFirst(): Promise<void> {
    await tick();
    const field = firstIssueField(issues, order);
    if (field !== null) {
      document.getElementById(inputIds[field] ?? '')?.focus();
    }
  }

  async function create(): Promise<void> {
    if (busy || done) {
      return;
    }
    failure = null;
    issues = validateAdministrator({ userName, displayName, password, passwordAgain }, tokenAccepted, check?.compromised === true, t);
    if (issues.length > 0) {
      await focusFirst();
      return;
    }
    busy = true;
    let created = false;
    try {
      await api.post('/setup', {
        token: wizard.token.trim(),
        userName,
        displayName: displayName.trim() === '' ? null : displayName.trim(),
        password,
        authenticatorRequested: authenticator
      });
      created = true;
      const signIn = (await api.post<SignInResponse>('/auth/sign-in', { userName, password }, { allowUnauthorized: true })).data;
      session.acceptSignIn(signIn);
      const me = (await api.get<Me>('/auth/me')).data;
      session.signedIn(me);
      applyUserLanguage(me);
      password = '';
      passwordAgain = '';
      check = null;
      wizard.clearToken();
      await oncreated();
    } catch (error) {
      if (created || (error instanceof ApiError && error.code === 'identity.setup-already-completed')) {
        window.location.assign(signInHref('/setup'));
        return;
      }

      issues = issuesFromError(error, { newPassword: 'password' });
      failure = issues.length > 0 ? null : describeError(error, t).title;
      if (issues.some((issue) => issue.field === 'token')) {
        wizard.tokenState = 'rejected';
      }
      await focusFirst();
    } finally {
      busy = false;
    }
  }

  async function setAuthenticator(value: boolean): Promise<void> {
    if (!done) {
      authenticator = value;
      return;
    }
    const progress = wizard.progress;
    if (progress === null) {
      return;
    }
    try {
      wizard.progress = (await api.put<SetupProgress>('/setup/authenticator', { requested: value }, { ifMatch: progress.version })).data;
    } catch (error) {
      failure = describeError(error, t).title;
    }
  }

  const describedBy = (field: string, hint?: string): string | undefined =>
    [hint, issueFor(issues, field) === null ? undefined : `${inputIds[field]}-error`].filter((value) => value !== undefined).join(' ') || undefined;
</script>

<section class="box" id="step-2" aria-label={t('wizard.admin.label')}>
  <h2>{t('wizard.admin.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <div class="f">
    <label for="w-user">{t('wizard.admin.userName')}</label>
    <input id="w-user" type="text" class="mono" autocomplete="username" autocapitalize="none" spellcheck="false" disabled={done || busy} value={done ? (wizard.progress?.administrator ?? '') : userName} oninput={(event) => (userName = event.currentTarget.value)} aria-invalid={issueFor(issues, 'userName') !== null} aria-describedby={describedBy('userName')} />
    {#if issueFor(issues, 'userName') !== null}<p class="error" id="w-user-error">{issueFor(issues, 'userName')}</p>{/if}
    <label for="w-name">{t('wizard.admin.name')}</label>
    <input id="w-name" type="text" autocomplete="name" disabled={done || busy} value={done ? (session.me?.user.displayName ?? '') : displayName} oninput={(event) => (displayName = event.currentTarget.value)} aria-invalid={issueFor(issues, 'displayName') !== null} aria-describedby={describedBy('displayName')} />
    {#if issueFor(issues, 'displayName') !== null}<p class="error" id="w-name-error">{issueFor(issues, 'displayName')}</p>{/if}
    {#if done}
      <span>{t('wizard.admin.password')}</span>
      <span class="value">{policy}</span>
    {:else}
      <label for="w-pw">{t('wizard.admin.password')}</label>
      <div class="stack">
        <input id="w-pw" type="password" autocomplete="new-password" disabled={done || busy} bind:value={password} oninput={schedulePasswordCheck} aria-invalid={issueFor(issues, 'password') !== null || leak === 'leaked'} aria-describedby={describedBy('password', 'w-pw-policy')} />
        <span id="w-pw-policy" class={['hint', { bad: leak === 'leaked' && !done }]} aria-live="polite">{policy}</span>
      </div>
      {#if issueFor(issues, 'password') !== null}<p class="error" id="w-pw-error">{issueFor(issues, 'password')}</p>{/if}
      <label for="w-pw2">{t('wizard.admin.passwordAgain')}</label>
      <input id="w-pw2" type="password" autocomplete="new-password" disabled={done || busy} bind:value={passwordAgain} aria-invalid={issueFor(issues, 'passwordAgain') !== null} aria-describedby={describedBy('passwordAgain')} />
      {#if issueFor(issues, 'passwordAgain') !== null}<p class="error" id="w-pw2-error">{issueFor(issues, 'passwordAgain')}</p>{/if}
    {/if}
  </div>
  <div class="swl sep">
    <label><span>{t('wizard.admin.authenticator')}</span><input type="checkbox" role="switch" class="sw" checked={authenticatorValue} onchange={(event) => void setAuthenticator(event.currentTarget.checked)} /></label>
  </div>
  {#if !done}
    <div class="status-panel">
      {#if issues.length > 0}
        <div class="msg err" role="alert"><span>{t('wizard.errors')}</span><ul class="issues">{#each issues as issue, index (index)}<li><a href={`#${inputIds[issue.field] ?? 'w-user'}`}>{issue.text}</a></li>{/each}</ul></div>
      {/if}
      {#if failure !== null}<p class="msg err" role="alert">{failure}</p>{/if}
      <div class="tb"><button type="button" class="pri" disabled={busy} onclick={() => void create()}>{t('wizard.admin.create')}</button></div>
    </div>
  {:else if failure !== null}
    <p class="msg err" role="alert">{failure}</p>
  {/if}
</section>
