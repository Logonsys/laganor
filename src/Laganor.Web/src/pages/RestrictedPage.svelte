<script lang="ts">
  import { tick } from 'svelte';
  import Enrolment from '../components/Enrolment.svelte';
  import PublicFrame from '../components/PublicFrame.svelte';
  import { api, session, setup } from '../lib/app.svelte';
  import type { Me, SignInResponse } from '../lib/api/types';
  import { describeError } from '../lib/errors';
  import { i18n, t } from '../lib/i18n.svelte';
  import { paths, router } from '../lib/router.svelte';
  import { issueFor, issuesFromError, passwordLength, type FieldIssue } from '../lib/setup';

  interface Props {
    restriction: string;
  }

  let { restriction }: Props = $props();

  let current = $state('');
  let password = $state('');
  let again = $state('');
  let busy = $state(false);
  let failure = $state<string | null>(null);
  let issues = $state<FieldIssue[]>([]);

  const hostName = $derived(setup.status?.hostName ?? '');
  const userName = $derived(session.me?.user.userName ?? '');

  async function reload(): Promise<void> {
    const me = (await api.get<Me>('/auth/me')).data;
    session.signedIn(me);
  }

  async function change(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (busy) {
      return;
    }
    issues = [];
    failure = null;
    if (password !== again) {
      issues = [{ field: 'again', text: t('wizard.admin.mismatch') }];
      return;
    }
    busy = true;
    try {
      const response = (await api.post<SignInResponse>('/auth/change-password', { currentPassword: current, newPassword: password })).data;
      session.acceptSignIn(response);
      current = '';
      password = '';
      again = '';
      await reload();
    } catch (error) {
      issues = issuesFromError(error);
      failure = issues.length > 0 ? null : describeError(error, t).title;
      current = '';
      await tick();
      document.getElementById(issueFor(issues, 'newPassword') !== null ? 'r-new' : 'r-current')?.focus();
    } finally {
      busy = false;
    }
  }

  async function signOut(): Promise<void> {
    busy = true;
    try {
      await api.post('/auth/sign-out', undefined, { allowUnauthorized: true });
    } catch {
      busy = false;
    }
    session.clear();
    router.navigate(paths.signIn);
  }
</script>

<svelte:head>
  <title>{restriction === 'password-change' ? t('restricted.password.title') : t('restricted.enrol.title')} - Laganor</title>
</svelte:head>

<PublicFrame brandHref={paths.host} statusText={t('restricted.status')} wide={restriction !== 'password-change'}>
  {#if restriction === 'password-change'}
    <form class="box" aria-label={t('restricted.password.title')} onsubmit={change} novalidate>
      <h1>{t('restricted.password.title')}<span class="mono">{userName}</span></h1>
      <p class="msg">{t('restricted.password.text')}</p>
      <div class="f">
        <label for="r-current">{t('restricted.password.current')}</label>
        <input id="r-current" type="password" autocomplete="current-password" bind:value={current} disabled={busy} />
        <label for="r-new">{t('restricted.password.new')}</label>
        <div class="stack">
          <input id="r-new" type="password" autocomplete="new-password" bind:value={password} disabled={busy} aria-invalid={issueFor(issues, 'newPassword') !== null} aria-describedby="r-new-hint" />
          <span class="hint" id="r-new-hint">{i18n.plural('wizard.admin.length', passwordLength(password))}</span>
          {#if issueFor(issues, 'newPassword') !== null}<span class="error-line">{issueFor(issues, 'newPassword')}</span>{/if}
        </div>
        <label for="r-again">{t('users.password.again')}</label>
        <div class="stack">
          <input id="r-again" type="password" autocomplete="new-password" bind:value={again} disabled={busy} aria-invalid={issueFor(issues, 'again') !== null} />
          {#if issueFor(issues, 'again') !== null}<span class="error-line">{issueFor(issues, 'again')}</span>{/if}
        </div>
      </div>
      <div class="status-panel">
        {#if failure !== null}<p class="msg err" role="alert">{failure}</p>{/if}
        <div class="tb">
          <button type="submit" class="pri" disabled={busy || current === '' || password === ''}>{t('restricted.password.save')}</button>
          <button type="button" disabled={busy} onclick={() => void signOut()}>{t('pending.signOut')}</button>
        </div>
      </div>
    </form>
  {:else}
    <section class="box" aria-label={t('restricted.enrol.title')}>
      <h1>{t('restricted.enrol.title')}<span class="mono">{userName}</span></h1>
      <p class="msg">{t('restricted.enrol.text')}</p>
      <div class="status-panel">
        <div class="tb"><button type="button" disabled={busy} onclick={() => void signOut()}>{t('pending.signOut')}</button></div>
      </div>
    </section>
    <Enrolment {hostName} doneHref={null} ondone={() => void reload()} />
  {/if}
</PublicFrame>
