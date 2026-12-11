<script lang="ts">
  import { onDestroy, onMount, tick } from 'svelte';
  import Box from '../components/Box.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import RolesBox from '../components/users/RolesBox.svelte';
  import RulesBox from '../components/users/RulesBox.svelte';
  import SessionsBox from '../components/users/SessionsBox.svelte';
  import SsoBox from '../components/users/SsoBox.svelte';
  import TokensBox from '../components/users/TokensBox.svelte';
  import UsersBox from '../components/users/UsersBox.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { saveText } from '../lib/download';
  import { i18n, t } from '../lib/i18n.svelte';
  import { canReadKeys } from '../lib/permissions';
  import { intervals, startPolling, type Poller } from '../lib/polling';
  import { hrefFor, router, type UsersTab } from '../lib/router.svelte';
  import { downloadName } from '../lib/setup';
  import { usersCsv } from '../lib/users';
  import { UsersPageState } from '../lib/usersPage.svelte';

  interface Props {
    tab: UsersTab;
  }

  let { tab }: Props = $props();

  const data = useShell();
  const page = new UsersPageState();
  const allowed = $derived(canReadKeys(session.role));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const users = $derived(page.users.data);
  const signedIn = $derived(new Set((page.sessions.data ?? []).map((entry) => entry.userId)).size);
  let poller: Poller | null = null;

  onMount(() => {
    if (allowed) {
      void page.load();
      poller = startPolling(() => page.refresh(), intervals.inventory);
    }
  });

  onDestroy(() => {
    poller?.stop();
  });

  async function changed(): Promise<void> {
    await Promise.all([page.refresh(), data.refreshUsers()]);
  }

  async function addUser(): Promise<void> {
    if (tab !== 'users') {
      router.navigate(hrefFor({ name: 'users', tab: 'users' }));
    }
    page.addingUser = true;
    await tick();
    document.getElementById('u-new-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('u-new-name')?.focus();
  }

  async function createToken(): Promise<void> {
    if (tab !== 'users' && tab !== 'tokens') {
      router.navigate(hrefFor({ name: 'users', tab: 'tokens' }));
    }
    page.creatingToken = true;
    await tick();
    document.getElementById('t-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('t-name')?.focus();
  }

  function exportCsv(): void {
    if (users !== null) {
      saveText(downloadName('laganor-users', 'csv'), usersCsv(users, page.requireSecondFactor, new Date(), { t, plural: i18n.plural }, page.sso.data?.displayName), 'text/csv');
    }
  }

  const tabs = $derived([
    { label: t('users.tab.users'), href: hrefFor({ name: 'users', tab: 'users' }), current: tab === 'users' },
    { label: t('users.tab.tokens', { count: i18n.number(page.activeTokens.length) }), href: hrefFor({ name: 'users', tab: 'tokens' }), current: tab === 'tokens' },
    { label: t('users.tab.sessions', { count: i18n.number(page.sessions.data?.length ?? 0) }), href: hrefFor({ name: 'users', tab: 'sessions' }), current: tab === 'sessions' },
    { label: t('users.tab.rules'), href: hrefFor({ name: 'users', tab: 'rules' }), current: tab === 'rules' },
    { label: t('users.tab.sso'), href: hrefFor({ name: 'users', tab: 'sso' }), current: tab === 'sso' }
  ]);

  const description = $derived(
    users === null
      ? undefined
      : [i18n.plural('users.count.users', users.length), i18n.plural('users.count.tokens', page.activeTokens.length), i18n.plural('users.count.signedIn', signedIn)].join(', ')
  );
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.administration') }, { label: t('tree.users') }]}
  title={t('tree.users')}
  {description}
  tabsLabel={t('users.sections')}
  tabHref={hrefFor({ name: 'users', tab })}
  tabs={allowed ? tabs : []}>
  {#snippet toolbar()}
    {#if allowed}
      <button type="button" class="pri" onclick={() => void addUser()}>{t('users.toolbar.add')}</button>
      <button type="button" onclick={() => void createToken()}>{t('users.toolbar.token')}</button>
      <button type="button" disabled={users === null} onclick={exportCsv}>{t('users.toolbar.csv')}</button>
    {/if}
  {/snippet}
</PaneHeader>

<div class="content boxes users">
  {#if !allowed}
    <Box title={t('tree.users')} wide empty emptyText={t('users.administratorsOnly')} />
  {:else if tab === 'users'}
    <UsersBox {page} onchanged={changed} />
    <RolesBox {page} />
    <RulesBox {page} onchanged={changed} />
    <TokensBox {page} onchanged={changed} />
    <SessionsBox {page} onchanged={changed} />
  {:else if tab === 'tokens'}
    <TokensBox {page} onchanged={changed} />
  {:else if tab === 'sessions'}
    <SessionsBox {page} onchanged={changed} />
  {:else if tab === 'sso'}
    <SsoBox {page} onchanged={changed} />
  {:else}
    <RulesBox {page} onchanged={changed} />
    <RolesBox {page} />
  {/if}
</div>
