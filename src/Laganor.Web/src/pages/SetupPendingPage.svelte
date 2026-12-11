<script lang="ts">
  import PublicFrame from '../components/PublicFrame.svelte';
  import { api, session } from '../lib/app.svelte';
  import { t } from '../lib/i18n.svelte';
  import { paths, router } from '../lib/router.svelte';

  let busy = $state(false);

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
  <title>{t('pending.title')} - Laganor</title>
</svelte:head>

<PublicFrame brandHref={paths.host} statusText={t('wizard.status.signedIn')}>
  <section class="box" aria-label={t('pending.title')}>
    <h1>{t('pending.title')}</h1>
    <p class="msg" role="status">{t('pending.text')}</p>
    <div class="status-panel">
      <div class="tb"><button type="button" disabled={busy} onclick={() => void signOut()}>{t('pending.signOut')}</button></div>
    </div>
  </section>
</PublicFrame>
