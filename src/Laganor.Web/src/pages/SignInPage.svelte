<script lang="ts">
  import { onMount, tick } from 'svelte';
  import PublicFrame from '../components/PublicFrame.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { api, applyUserLanguage, session } from '../lib/app.svelte';
  import { ApiError } from '../lib/api/client';
  import type { Me, SecondFactorChallenge, SignInOptions, SignInResponse } from '../lib/api/types';
  import { describeError } from '../lib/errors';
  import { i18n, t } from '../lib/i18n.svelte';
  import { paths, router } from '../lib/router.svelte';
  import { knownSsoError, safeReturnTo } from '../lib/sso';

  interface Props {
    returnTo: string | null;
  }

  let { returnTo }: Props = $props();

  type Method = 'app' | 'recovery';

  let userName = $state('');
  let password = $state('');
  let challenge = $state<string | null>(null);
  let method = $state<Method>('app');
  let code = $state('');
  let busy = $state(false);
  let failure = $state<{ title: string; code: string } | null>(null);
  let passwordInput = $state<HTMLInputElement | null>(null);
  let codeInput = $state<HTMLInputElement | null>(null);

  let options = $state<SignInOptions | null>(null);
  const ssoError = knownSsoError(new URLSearchParams(window.location.search).get('sso-error'));
  const passwordOpen = $derived(options === null || options.passwordSignIn !== 'nobody');
  const ssoHref = $derived('/api/v1/auth/sso/start?returnTo=' + encodeURIComponent(safeReturnTo(returnTo)));

  onMount(() => {
    void api
      .get<SignInOptions>('/auth/sign-in-options', { allowUnauthorized: true })
      .then((response) => (options = response.data))
      .catch(() => (options = { passwordSignIn: 'everyone' }));
  });

  const methods = $derived<{ value: Method; label: string }[]>([
    { value: 'app', label: t('signIn.second.app') },
    { value: 'recovery', label: t('signIn.second.recovery') }
  ]);

  function describe(error: unknown): { title: string; code: string } {
    if (error instanceof ApiError && error.status === 429) {
      return {
        title: error.retryAfterSeconds === null ? t('signIn.rateLimited') : i18n.plural('signIn.retryAfter', error.retryAfterSeconds),
        code: error.code
      };
    }
    return describeError(error, t);
  }

  async function finish(response: SignInResponse): Promise<void> {
    session.acceptSignIn(response);
    const me = (await api.get<Me>('/auth/me')).data;
    session.signedIn(me);
    applyUserLanguage(me);
    router.navigate(returnTo ?? paths.host, { replace: true });
  }

  async function submit(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (busy) {
      return;
    }
    busy = true;
    failure = null;
    try {
      const response = await api.request<SignInResponse | SecondFactorChallenge>('POST', '/auth/sign-in', { body: { userName, password }, allowUnauthorized: true });
      password = '';
      if (response.status === 202 && 'challenge' in response.data) {
        challenge = response.data.challenge;
        code = '';
        await tick();
        codeInput?.focus();
        return;
      }
      await finish(response.data as SignInResponse);
    } catch (error) {
      password = '';
      failure = describe(error);
      passwordInput?.focus();
    } finally {
      busy = false;
    }
  }

  async function submitCode(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (busy || challenge === null) {
      return;
    }
    busy = true;
    failure = null;
    try {
      const body = method === 'app' ? { challenge, code: code.trim() } : { challenge, recoveryCode: code.trim() };
      const response = await api.post<SignInResponse>('/auth/sign-in/second-factor', body, { allowUnauthorized: true });
      code = '';
      challenge = null;
      await finish(response.data);
    } catch (error) {
      code = '';
      failure = describe(error);
      codeInput?.focus();
    } finally {
      busy = false;
    }
  }

  function restart(): void {
    challenge = null;
    code = '';
    failure = null;
  }
</script>

<svelte:head>
  <title>{t('signIn.title')} - Laganor</title>
</svelte:head>

<PublicFrame brandHref={paths.signIn}>
  {#if challenge === null}
    <form class="box" aria-label={t('signIn.title')} onsubmit={submit} novalidate>
      <h1>{t('signIn.title')}</h1>
      <p class="msg">{passwordOpen ? t('signIn.description') : t('signIn.ssoOnly')}</p>
      {#if ssoError !== null}
        <p class="msg err sep" role="alert" id="sign-in-sso-error">{t(`signIn.ssoError.${ssoError}`)}<span class="code mono">{ssoError}</span><span class="fix-line">{t(`signIn.ssoError.${ssoError}.fix`)}</span></p>
      {/if}
      {#if passwordOpen}
      <div class="f">
        <label for="sign-in-user">{t('signIn.userName')}</label>
        <input id="sign-in-user" type="text" autocomplete="username" autocapitalize="none" spellcheck="false" required bind:value={userName} />
        <label for="sign-in-password">{t('signIn.password')}</label>
        <input id="sign-in-password" type="password" autocomplete="current-password" required bind:value={password} bind:this={passwordInput} aria-describedby={failure === null ? undefined : 'sign-in-error'} />
      </div>
      <div class="status-panel">
        {#if failure !== null}<p class="msg err" role="alert" id="sign-in-error">{failure.title}{#if failure.code}<span class="code mono">{failure.code}</span>{/if}</p>{/if}
        <div class="tb"><button type="submit" class="pri" disabled={busy || userName.trim() === '' || password === ''}>{t('signIn.submit')}</button></div>
        {#if options?.passwordSignIn === 'administrators'}<p class="hint">{t('signIn.administratorsOnly')}</p>{/if}
      </div>
      {/if}
      {#if options?.sso != null}
        <div class="status-panel sso-entry">
          {#if passwordOpen}<p class="divider" aria-hidden="true"><span>{t('signIn.or')}</span></p>{/if}
          <a class={['button-link wide', { pri: !passwordOpen }]} href={ssoHref}>{t('signIn.withSso', { name: options.sso.displayName })}</a>
          {#if !passwordOpen}<p class="hint">{t('signIn.ssoOnlyHint')}</p>{/if}
        </div>
      {/if}
    </form>
  {:else}
    <form class="box" aria-label={t('signIn.second.title')} onsubmit={submitCode} novalidate>
      <h1>{t('signIn.second.title')}<span class="mono">{userName}</span></h1>
      <p class="msg">{t('signIn.second.description')}</p>
      <div class="f">
        <span>{t('signIn.second.method')}</span>
        <Segmented fill name="sign-in-method" label={t('signIn.second.method')} options={methods} value={method} onchange={(value) => { method = value; code = ''; void tick().then(() => codeInput?.focus()); }} />
        <label for="sign-in-code">{method === 'app' ? t('signIn.second.code') : t('signIn.second.recoveryCode')}</label>
        {#if method === 'app'}
          <input id="sign-in-code" type="text" class="mono code-input" inputmode="numeric" autocomplete="one-time-code" maxlength="7" spellcheck="false" required bind:value={code} bind:this={codeInput} aria-describedby={failure === null ? undefined : 'sign-in-error'} />
        {:else}
          <input id="sign-in-code" type="text" class="mono" autocomplete="off" autocapitalize="none" spellcheck="false" maxlength="24" required bind:value={code} bind:this={codeInput} aria-describedby={failure === null ? undefined : 'sign-in-error'} />
        {/if}
      </div>
      <div class="status-panel">
        {#if failure !== null}<p class="msg err" role="alert" id="sign-in-error">{failure.title}{#if failure.code}<span class="code mono">{failure.code}</span>{/if}</p>{/if}
        <div class="tb">
          <button type="submit" class="pri" disabled={busy || code.trim() === ''}>{t('signIn.second.submit')}</button>
          <button type="button" onclick={restart}>{t('signIn.second.back')}</button>
        </div>
      </div>
    </form>
  {/if}
</PublicFrame>
