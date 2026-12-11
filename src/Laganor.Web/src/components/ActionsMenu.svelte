<script lang="ts">
  import { tick } from 'svelte';
  import type { MenuAction } from '../lib/actions';

  interface Props {
    id: string;
    label: string;
    actions: MenuAction[];
    disabled?: boolean;
    onselect: (id: string) => void;
  }

  let { id, label, actions, disabled = false, onselect }: Props = $props();

  let open = $state(false);
  let trigger = $state<HTMLButtonElement | null>(null);
  let menu = $state<HTMLUListElement | null>(null);

  function items(): HTMLButtonElement[] {
    return menu === null ? [] : [...menu.querySelectorAll<HTMLButtonElement>('[role="menuitem"]:not(:disabled)')];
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

  function choose(action: MenuAction): void {
    hide(true);
    onselect(action.id);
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
</script>

<svelte:window onclick={onWindowClick} />

<div class="actions-menu">
  <button
    bind:this={trigger}
    type="button"
    aria-haspopup="menu"
    aria-expanded={open}
    aria-controls={id}
    {disabled}
    onclick={() => (open ? hide(false) : void show())}
    onkeydown={onTriggerKey}>{label}</button>
  {#if open}
    <ul bind:this={menu} {id} class="menu" role="menu" aria-label={label} tabindex="-1" onkeydown={onMenuKey}>
      {#each actions as action (action.id)}
        <li role="none"><button type="button" role="menuitem" tabindex="-1" disabled={action.disabled} onclick={() => choose(action)}>{action.label}</button></li>
      {/each}
    </ul>
  {/if}
</div>
