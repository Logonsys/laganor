<script lang="ts">
  import { tick } from 'svelte';
  import { t } from '../lib/i18n.svelte';
  import { paths, router } from '../lib/router.svelte';

  interface Props {
    label: string;
    displayName: string;
    roleText: string;
    onsignout: () => Promise<void>;
  }

  let { label, displayName, roleText, onsignout }: Props = $props();

  let open = $state(false);
  let busy = $state(false);
  let trigger = $state<HTMLButtonElement | null>(null);
  let menu = $state<HTMLUListElement | null>(null);

  function items(): HTMLButtonElement[] {
    return menu === null ? [] : [...menu.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')];
  }

  async function show(focusLast = false): Promise<void> {
    open = true;
    await tick();
    const list = items();
    (focusLast ? list.at(-1) : list[0])?.focus();
  }

  function hide(restoreFocus: boolean): void {
    open = false;
    if (restoreFocus) {
      trigger?.focus();
    }
  }

  function onTriggerKey(event: KeyboardEvent): void {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      void show(event.key === 'ArrowUp');
    }
  }

  function onMenuKey(event: KeyboardEvent): void {
    const list = items();
    const index = list.findIndex((item) => item === document.activeElement);
    if (event.key === 'Escape') {
      event.preventDefault();
      hide(true);
    } else if (event.key === 'ArrowDown') {
      event.preventDefault();
      list[(index + 1) % list.length]?.focus();
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      list[(index - 1 + list.length) % list.length]?.focus();
    } else if (event.key === 'Home') {
      event.preventDefault();
      list[0]?.focus();
    } else if (event.key === 'End') {
      event.preventDefault();
      list.at(-1)?.focus();
    } else if (event.key === 'Tab') {
      hide(false);
    }
  }

  function onWindowClick(event: MouseEvent): void {
    if (open && event.target instanceof Node && trigger !== null && !trigger.parentElement?.contains(event.target)) {
      hide(false);
    }
  }

  async function signOut(): Promise<void> {
    busy = true;
    try {
      await onsignout();
    } finally {
      busy = false;
      open = false;
    }
  }
</script>

<svelte:window onclick={onWindowClick} />

<div class="user">
  <button
    bind:this={trigger}
    type="button"
    class="mono"
    aria-haspopup="menu"
    aria-expanded={open}
    aria-controls="user-menu"
    onclick={() => (open ? hide(false) : void show())}
    onkeydown={onTriggerKey}>{label}</button>
  {#if open}
    <ul bind:this={menu} id="user-menu" class="menu" role="menu" aria-label={t('user.menu')} tabindex="-1" onkeydown={onMenuKey}>
      <li role="none" class="who"><b>{displayName}</b><span>{roleText}</span></li>
      <li role="none"><button type="button" role="menuitem" tabindex="-1" onclick={() => { hide(false); router.navigate(paths.security); }}>{t('user.security')}</button></li>
      <li role="none"><button type="button" role="menuitem" tabindex="-1" disabled={busy} onclick={signOut}>{t('user.signOut')}</button></li>
    </ul>
  {/if}
</div>
