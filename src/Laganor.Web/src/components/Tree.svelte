<script lang="ts">
  import { tick } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { i18n, t } from '../lib/i18n.svelte';
  import { flatten, icons, type FlatNode, type TreeNode } from '../lib/tree';
  import { describeError } from '../lib/errors';

  interface Props {
    root: TreeNode | null;
    filter: string;
    currentHref: string;
    error: unknown;
  }

  let { root, filter, currentHref, error }: Props = $props();

  const collapsed = new SvelteSet<string>();
  let focusId = $state<string | null>(null);
  let list = $state<HTMLUListElement | null>(null);

  const rows = $derived(root === null ? [] : flatten(root, collapsed, filter, i18n.language));
  const currentId = $derived(rows.find((row) => row.node.href === currentHref)?.node.id ?? null);
  const tabbableId = $derived(rows.some((row) => row.node.id === focusId) ? focusId : (currentId ?? rows[0]?.node.id ?? null));
  const failure = $derived(root === null && error !== null ? describeError(error, t) : null);

  function toggle(row: FlatNode, expand?: boolean): void {
    if (!row.expandable || filter.trim() !== '') {
      return;
    }
    const open = expand ?? !row.expanded;
    if (open) {
      collapsed.delete(row.node.id);
    } else {
      collapsed.add(row.node.id);
    }
  }

  async function focusRow(id: string | null | undefined): Promise<void> {
    if (id === null || id === undefined) {
      return;
    }
    focusId = id;
    await tick();
    const items = list === null ? [] : [...list.querySelectorAll<HTMLElement>('[data-node]')];
    items.find((item) => item.dataset.node === id)?.focus();
  }

  function onKeydown(event: KeyboardEvent, row: FlatNode, index: number): void {
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        void focusRow(rows[index + 1]?.node.id);
        break;
      case 'ArrowUp':
        event.preventDefault();
        void focusRow(rows[index - 1]?.node.id);
        break;
      case 'Home':
        event.preventDefault();
        void focusRow(rows[0]?.node.id);
        break;
      case 'End':
        event.preventDefault();
        void focusRow(rows.at(-1)?.node.id);
        break;
      case 'ArrowRight':
        event.preventDefault();
        if (row.expandable && !row.expanded) {
          toggle(row, true);
        } else if (row.expanded) {
          void focusRow(rows[index + 1]?.node.id);
        }
        break;
      case 'ArrowLeft':
        event.preventDefault();
        if (row.expanded && filter.trim() === '') {
          toggle(row, false);
        } else {
          void focusRow(row.parentId);
        }
        break;
      case 'Enter':
      case ' ':
        if (row.node.href === null) {
          event.preventDefault();
          toggle(row);
        } else if (event.key === ' ') {
          event.preventDefault();
          (event.currentTarget as HTMLAnchorElement).click();
        }
        break;
    }
  }

  function onClick(event: MouseEvent, row: FlatNode): void {
    focusId = row.node.id;
    const onCaret = event.target instanceof Element && event.target.closest('.caret') !== null;
    if (row.node.href === null || (onCaret && row.expandable)) {
      event.preventDefault();
      toggle(row);
    }
  }
</script>

<nav class="tree" aria-label={t('tree.label')}>
  {#if failure !== null}
    <p class="empty" role="alert">{failure.title}{#if failure.code} <span class="mono">{failure.code}</span>{/if}</p>
  {:else if root === null}
    <p class="empty" role="status">{t('state.loading')}</p>
  {:else if rows.length === 0}
    <p class="empty" role="status">{t('tree.noMatch')}</p>
  {:else}
    <ul bind:this={list} role="tree" aria-label={t('tree.label')}>
      {#each rows as row, index (row.node.id)}
        <li role="none">
          <a
            role="treeitem"
            class="lv{Math.min(row.level, 3)}"
            class:grp={row.node.group}
            href={row.node.href ?? undefined}
            data-node={row.node.id}
            tabindex={row.node.id === tabbableId ? 0 : -1}
            aria-level={row.level + 1}
            aria-setsize={row.setSize}
            aria-posinset={row.position}
            aria-expanded={row.expandable ? row.expanded : undefined}
            aria-selected={row.node.id === currentId}
            aria-current={row.node.id === currentId ? 'page' : undefined}
            onkeydown={(event) => onKeydown(event, row, index)}
            onclick={(event) => onClick(event, row)}
            onfocus={() => (focusId = row.node.id)}>
            <svg class="caret" class:leaf={!row.expandable} class:closed={row.expandable && !row.expanded} aria-hidden="true" width="8" height="8" viewBox="0 0 8 8" fill="none" stroke-width="1.5"><path d="M1.5 2.5L4 5.5l2.5-3"></path></svg>
            <svg class="icon ic-{row.node.tone}" aria-hidden="true" width="12" height="12" viewBox="0 0 12 12" fill="none" stroke-width="1.3" stroke-linejoin="round"><path d={icons[row.node.icon]}></path></svg>
            <span class="lbl">{row.node.label}</span>
            {#if row.node.meta !== ''}<span class="meta mono tx-{row.node.metaTone}">{row.node.meta}</span>{/if}
          </a>
        </li>
      {/each}
    </ul>
  {/if}
</nav>
