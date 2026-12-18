<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import { api, session } from '../lib/app.svelte';
  import { canReadAudit } from '../lib/permissions';
  import type { Me, SignOutResult } from '../lib/api/types';
  import { provideShell } from '../lib/context';
  import { ShellData } from '../lib/data.svelte';
  import { formatBytes } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { hrefFor, paths, router } from '../lib/router.svelte';
  import { buildTree } from '../lib/tree';
  import { engineName } from '../lib/names';
  import { displayVersion } from '../lib/display';
  import Dock from './Dock.svelte';
  import type { DockTab } from './dock';
  import StatusBar from './StatusBar.svelte';
  import TopBar from './TopBar.svelte';
  import { announcedUpdate } from '../lib/updates';
  import Tree from './Tree.svelte';
  import HostPage from '../pages/HostPage.svelte';
  import SourcePage from '../pages/SourcePage.svelte';
  import RestorePage from '../pages/RestorePage.svelte';
  import AddSourcePage from '../pages/AddSourcePage.svelte';
  import AddTargetPage from '../pages/AddTargetPage.svelte';
  import TargetsPage from '../pages/TargetsPage.svelte';
  import TargetPage from '../pages/TargetPage.svelte';
  import KeysPage from '../pages/KeysPage.svelte';
  import UsersPage from '../pages/UsersPage.svelte';
  import SystemPage from '../pages/SystemPage.svelte';
  import AuditPage from '../pages/AuditPage.svelte';
  import SecurityPage from '../pages/SecurityPage.svelte';
  import AuthenticatorPage from '../pages/AuthenticatorPage.svelte';
  import NotFoundPage from '../pages/NotFoundPage.svelte';
  import NotificationsPage from '../pages/NotificationsPage.svelte';
  import SecretSourcesPage from '../pages/SecretSourcesPage.svelte';

  interface Props {
    me: Me;
  }

  let { me }: Props = $props();

  const data = untrack(() => new ShellData(me.effectiveRole));
  provideShell(data);

  let filter = $state('');
  let dockTab = $state<DockTab>('tasks');
  let language = i18n.language;

  onMount(() => {
    data.start();
    return () => data.stop();
  });

  $effect(() => {
    const current = i18n.language;
    if (current !== language) {
      language = current;
      untrack(() => void data.refreshLocalized());
    }
  });

  const hostName = $derived(data.system.data?.hostName ?? null);
  const warnings = $derived(data.overview.data?.warnings ?? []);

  const tree = $derived.by(() => {
    const engines = data.engines.data;
    const sources = data.sources.data;
    const targets = data.targets.data;
    if (engines === null || sources === null || targets === null) {
      return null;
    }
    return buildTree(
      {
        hostName: hostName ?? t('tree.server'),
        engines,
        sources,
        targets,
        keys: data.keys.data,
        users: data.userCount.data,
        notifications: data.notificationChannels.data,
        secretSources: data.secretSources.data,
        audit: canReadAudit(session.role),
        overview: data.overview.data
      },
      {
        engineName: (id) => engineName(id, engines),
        keyState: (state) => t(`key.state.${state}`),
        toneText: (tone) => t(`tone.${tone}`),
        bytes: (value) => formatBytes(value, i18n.language),
        disabled: t('tone.disabled'),
        storageTargets: t('tree.storageTargets'),
        encryptionKeys: t('tree.encryptionKeys'),
        administration: t('tree.administration'),
        system: t('tree.system'),
        users: t('tree.users'),
        notifications: t('tree.notifications'),
        secretSources: t('tree.secretSources'),
        audit: t('tree.audit')
      }
    );
  });

  const treeHref = $derived(
    router.route.name === 'add-target'
      ? paths.targetList
      : router.route.name === 'source' || router.route.name === 'restore' || router.route.name === 'edit-source'
        ? hrefFor({ name: 'source', id: router.route.id })
        : router.route.name === 'edit-target'
          ? hrefFor({ name: 'target', id: router.route.id })
        : router.route.name === 'users'
          ? hrefFor({ name: 'users', tab: 'users' })
          : (router.location.split('?')[0] ?? '/')
  );

  const treeError = $derived(
    [data.engines, data.sources, data.targets].find((resource) => resource.status === 'error')?.error ?? null
  );

  async function openDock(tab: DockTab): Promise<void> {
    dockTab = tab;
    await tick();
    document.getElementById(`dock-tab-${tab}`)?.focus();
  }

  async function signOut(): Promise<void> {
    let provider: string | null = null;
    try {
      provider = (await api.post<SignOutResult>('/auth/sign-out', undefined, { allowUnauthorized: true })).data?.providerSignOutUrl ?? null;
    } catch {
      session.clear();
    }
    if (provider !== null) {
      window.location.assign(provider);
      return;
    }
    session.clear();
    router.navigate(paths.signIn);
  }
</script>

<div class="app">
  <a class="skip" href="#main">{t('shell.skip')}</a>
  <TopBar
    {me}
    version={data.system.data === null ? null : displayVersion(data.system.data.version)}
    {hostName}
    failedTasks={data.failedOperations.data ?? 0}
    warnings={warnings.length}
    warningsAreErrors={warnings.some((warning) => warning.severity === 'error')}
    update={announcedUpdate(warnings)}
    bind:filter
    onopen={openDock}
    onsignout={signOut} />
  <div class="work">
    <Tree root={tree} {filter} currentHref={treeHref} error={treeError} />
    <div class="pane">
      <main class="main" id="main" tabindex="-1">
        {#if router.route.name === 'host'}
          <HostPage tab={router.route.tab ?? 'summary'} />
        {:else if router.route.name === 'source'}
          <SourcePage id={router.route.id} tab={router.route.tab} runId={router.route.runId} />
        {:else if router.route.name === 'restore'}
          {#key `${router.route.id}|${router.route.database ?? ''}|${router.route.backup ?? ''}`}<RestorePage id={router.route.id} database={router.route.database} backup={router.route.backup} />{/key}
        {:else if router.route.name === 'add-source'}
          <AddSourcePage editId={null} />
        {:else if router.route.name === 'edit-source'}
          {#key router.route.id}<AddSourcePage editId={router.route.id} />{/key}
        {:else if router.route.name === 'add-target'}
          <AddTargetPage editId={null} />
        {:else if router.route.name === 'edit-target'}
          {#key router.route.id}<AddTargetPage editId={router.route.id} />{/key}
        {:else if router.route.name === 'targets'}
          <TargetsPage />
        {:else if router.route.name === 'target'}
          <TargetPage id={router.route.id} />
        {:else if router.route.name === 'key' || router.route.name === 'keys'}
          <KeysPage id={router.route.name === 'key' ? router.route.id : null} />
        {:else if router.route.name === 'users'}
          <UsersPage tab={router.route.tab} />
        {:else if router.route.name === 'system'}
          <SystemPage />
        {:else if router.route.name === 'notifications'}
          <NotificationsPage />
        {:else if router.route.name === 'secret-sources'}
          <SecretSourcesPage />
        {:else if router.route.name === 'audit'}
          <AuditPage />
        {:else if router.route.name === 'security'}
          <SecurityPage />
        {:else if router.route.name === 'authenticator'}
          <AuthenticatorPage />
        {:else}
          <NotFoundPage path={router.location} />
        {/if}
      </main>
      <Dock {data} role={me.effectiveRole} active={dockTab} onselect={(tab) => (dockTab = tab)} />
    </div>
  </div>
  <StatusBar {hostName} role={me.effectiveRole} vault={data.system.data?.vault.protector ?? null} />
</div>
