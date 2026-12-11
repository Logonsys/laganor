<script lang="ts">
  import { i18n, t } from '../lib/i18n.svelte';
  import type { Me } from '../lib/api/types';
  import type { DockTab } from './dock';
  import Mark from './Mark.svelte';
  import UserMenu from './UserMenu.svelte';

  interface Props {
    me: Me;
    version: string | null;
    hostName: string | null;
    failedTasks: number;
    warnings: number;
    warningsAreErrors: boolean;
    filter: string;
    onopen: (tab: DockTab) => void;
    onsignout: () => Promise<void>;
  }

  let { me, version, hostName, failedTasks, warnings, warningsAreErrors, filter = $bindable(), onopen, onsignout }: Props = $props();

  const userLabel = $derived(hostName === null ? me.user.userName : `${me.user.userName}@${hostName}`);
</script>

<header class="bar">
  <Mark href="/" />
  {#if version !== null}<span class="mono ver">{version}</span>{/if}
  <label class="search">
    <span class="sr-only">{t('topbar.search')}</span>
    <input type="search" placeholder={t('topbar.search')} bind:value={filter} autocomplete="off" spellcheck="false" />
  </label>
  {#if failedTasks > 0}
    <a class="sig-bad" href="#dock" onclick={(event) => { event.preventDefault(); onopen('tasks'); }}>{i18n.plural('topbar.failedTasks', failedTasks)}</a>
  {/if}
  {#if warnings > 0}
    <a class={warningsAreErrors ? 'sig-bad' : 'sig-warn'} href="#dock" onclick={(event) => { event.preventDefault(); onopen('warnings'); }}>{i18n.plural('topbar.warnings', warnings)}</a>
  {/if}
  <UserMenu label={userLabel} displayName={me.user.displayName} roleText={t(`role.${me.effectiveRole}`)} {onsignout} />
</header>
