<script lang="ts">
  import { onDestroy, onMount, tick } from 'svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import ExternalSecretsBox from '../components/secrets/ExternalSecretsBox.svelte';
  import SecretSourcesBox from '../components/secrets/SecretSourcesBox.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { allows } from '../lib/permissions';
  import { intervals, startPolling, type Poller } from '../lib/polling';
  import { hrefFor } from '../lib/router.svelte';
  import { externalState } from '../lib/secretSources';
  import { SecretSourcesPageState } from '../lib/secretSourcesPage.svelte';

  const data = useShell();
  const page = new SecretSourcesPageState();
  const administrator = $derived(allows(session.role, 'administer'));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const sources = $derived(data.secretSources.data);
  const secrets = $derived(page.secrets.data);
  const unavailable = $derived((secrets ?? []).filter((secret) => externalState(secret) === 'unavailable' && secret.lastAttemptUtc != null).length);
  const stale = $derived((secrets ?? []).filter((secret) => externalState(secret) === 'stale').length);
  let poller: Poller | null = null;
  let language = i18n.language;

  onMount(() => {
    void page.load();
    poller = startPolling(() => page.loadSecrets(), intervals.inventory);
  });

  onDestroy(() => {
    poller?.stop();
  });

  $effect(() => {
    if (i18n.language !== language) {
      language = i18n.language;
      void page.load();
    }
  });

  async function changed(): Promise<void> {
    await Promise.all([data.refreshSecretSources(), page.loadSecrets()]);
  }

  async function add(): Promise<void> {
    page.adding = true;
    await tick();
    document.getElementById('s-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('s-name')?.focus();
  }

  const description = $derived(
    sources === null
      ? undefined
      : sources.length === 0
        ? t('secretSources.description.none')
        : [i18n.plural('secretSources.count.sources', sources.length), ...(secrets === null ? [] : [i18n.plural('secretSources.count.secrets', secrets.length)])].join(', ')
  );

  const stateText = $derived(
    unavailable > 0 ? i18n.plural('secretSources.state.headerUnavailable', unavailable) : stale > 0 ? i18n.plural('secretSources.state.headerStale', stale) : undefined
  );
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.administration') }, { label: t('tree.secretSources') }]}
  title={t('tree.secretSources')}
  {stateText}
  stateTone={unavailable > 0 ? 'bad' : 'warn'}
  {description}
  tabsLabel={t('secretSources.sections')}
  tabHref={hrefFor({ name: 'secret-sources' })}>
  {#snippet toolbar()}
    {#if administrator}
      <button type="button" class="pri" disabled={page.options.data === null} onclick={() => void add()}>{t('secretSources.toolbar.add')}</button>
    {/if}
  {/snippet}
</PaneHeader>

<div class="content boxes secret-sources">
  <SecretSourcesBox {page} {administrator} onchanged={changed} />
  <ExternalSecretsBox {page} {administrator} />
</div>
