<script lang="ts">
  import { onMount } from 'svelte';
  import Shell from './components/Shell.svelte';
  import RestrictedPage from './pages/RestrictedPage.svelte';
  import SetupPendingPage from './pages/SetupPendingPage.svelte';
  import SetupWizardPage from './pages/SetupWizardPage.svelte';
  import SignInPage from './pages/SignInPage.svelte';
  import StartupPage from './pages/StartupPage.svelte';
  import { api, applyUserLanguage, handleSetupRequired, session, setup } from './lib/app.svelte';
  import { ApiError } from './lib/api/client';
  import type { Me, SetupStatus } from './lib/api/types';
  import { paths, router } from './lib/router.svelte';

  let startupError = $state<unknown>(null);
  let starting = $state(true);

  async function start(): Promise<void> {
    starting = true;
    startupError = null;
    try {
      const status = (await api.get<SetupStatus>('/setup')).data;
      setup.set(status);
      if (status.setupRequired) {
        handleSetupRequired();
        return;
      }
      if (router.route.name !== 'sign-in') {
        const me = (await api.get<Me>('/auth/me', { allowUnauthorized: router.route.name === 'setup' })).data;
        session.signedIn(me);
        applyUserLanguage(me);
      }
    } catch (error) {
      if (error instanceof ApiError && error.status === 401 && router.route.name === 'setup') {
        router.navigate(paths.signIn, { replace: true });
      } else if (!(error instanceof ApiError && (error.status === 401 || error.code === 'server.setup-required'))) {
        startupError = error;
      }
    } finally {
      starting = false;
    }
  }

  onMount(() => {
    const stop = router.start();
    void start();
    return stop;
  });

  const administrator = $derived(session.me?.effectiveRole === 'administrator');
  const unfinished = $derived(setup.status !== null && !setup.status.setupRequired && !setup.status.setupFinished);

  $effect(() => {
    if (!starting && session.me === null && startupError === null && router.route.name !== 'sign-in' && router.route.name !== 'setup') {
      void start();
    }
  });

  $effect(() => {
    if (starting || session.me === null) {
      return;
    }
    if (unfinished && administrator && router.route.name !== 'setup' && router.route.name !== 'sign-in') {
      router.navigate(paths.setup, { replace: true });
    } else if (setup.finished && router.route.name === 'setup') {
      router.navigate(paths.host, { replace: true });
    }
  });
</script>

{#if router.route.name === 'setup' && (setup.status === null || setup.status.setupRequired || (session.me !== null && administrator))}
  <SetupWizardPage />
{:else if router.route.name === 'sign-in'}
  <SignInPage returnTo={router.route.returnTo} />
{:else if session.me != null && session.me.restriction != null && router.route.name !== 'setup'}
  <RestrictedPage restriction={session.me.restriction} />
{:else if session.me !== null && unfinished && !administrator}
  <SetupPendingPage />
{:else if session.me !== null && router.route.name !== 'setup'}
  {#key session.me.user.id}
    <Shell me={session.me} />
  {/key}
{:else}
  <StartupPage error={startupError} onretry={start} />
{/if}
