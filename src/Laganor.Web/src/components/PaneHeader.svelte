<script lang="ts">
  import type { Snippet } from 'svelte';
  import { t } from '../lib/i18n.svelte';
  import type { Tone } from '../lib/tone';
  import type { PaneTab } from './pane';

  export interface Crumb {
    label: string;
    href?: string;
  }

  interface Props {
    crumbs: Crumb[];
    title: string;
    stateText?: string;
    stateTone?: Tone;
    description?: string;
    tabsLabel: string;
    tabHref: string;
    toolbar?: Snippet;
    tabs?: PaneTab[];
  }

  let { crumbs, title, stateText, stateTone = 'calm', description, tabsLabel, tabHref, toolbar, tabs }: Props = $props();
</script>

<svelte:head>
  <title>{title} - Laganor</title>
</svelte:head>

<div class="obj">
  <div class="ohead">
    <nav aria-label={t('pane.breadcrumb')}>
      <ol class="crumb mono">
        {#each crumbs as crumb, index (index)}
          <li>{#if crumb.href !== undefined && index < crumbs.length - 1}<a href={crumb.href}>{crumb.label}</a>{:else}<span aria-current={index === crumbs.length - 1 ? 'page' : undefined}>{crumb.label}</span>{/if}</li>
        {/each}
      </ol>
    </nav>
    <div class="title">
      <h1>{title}</h1>
      {#if stateText}<span class="state tx-{stateTone}">{stateText}</span>{/if}
      {#if description}<span class="desc">{description}</span>{/if}
    </div>
  </div>
  {#if toolbar}<div class="tb">{@render toolbar()}</div>{/if}
</div>
{#if tabs === undefined || tabs.length > 0}
  <nav class="tabs" aria-label={tabsLabel}>
    {#if tabs === undefined}
      <a href={tabHref} aria-current="page">{t('pane.summary')}</a>
    {:else}
      {#each tabs as tab (tab.href)}<a href={tab.href} aria-current={tab.current ? 'page' : undefined}>{tab.label}</a>{/each}
    {/if}
  </nav>
{/if}
