<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import JobsBox from './jobs/JobsBox.svelte';
  import WeekBox from './jobs/WeekBox.svelte';
  import EditorBox from './jobs/EditorBox.svelte';
  import RulesBox from './jobs/RulesBox.svelte';
  import KeepBox from './jobs/KeepBox.svelte';
  import GiveBox from './jobs/GiveBox.svelte';
  import { useShell } from '../../lib/context';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { evaluateDelay, JobsPageState, previewDelay } from '../../lib/jobsPage.svelte';
  import { router } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';

  interface Props {
    page: SourcePageState;
    canOperate: boolean;
    canAdminister: boolean;
  }

  let { page, canOperate, canAdminister }: Props = $props();

  const data = useShell();
  const jobs = new JobsPageState(untrack(() => page.id), t);
  let leaving = $state<string | null>(null);
  let leaveBar = $state<HTMLDivElement | null>(null);

  onMount(() => {
    void jobs.load();
    return router.guard((href) => {
      if (!jobs.dirty) {
        return true;
      }
      if (href !== '') {
        leaving = href;
        void tick().then(() => {
          leaveBar?.scrollIntoView({ block: 'nearest' });
          leaveBar?.querySelector<HTMLButtonElement>('button')?.focus();
        });
      }
      return false;
    });
  });

  let seenLanguage = untrack(() => i18n.language);
  $effect(() => {
    const language = i18n.language;
    untrack(() => {
      if (language !== seenLanguage) {
        seenLanguage = language;
        jobs.invalidatePlan();
        void jobs.load();
      }
    });
  });

  const backupStates = $derived(
    (data.operations.data?.items ?? [])
      .filter((operation) => operation.kind === 'backup' && operation.sourceId === page.id)
      .map((operation) => `${operation.id}:${operation.state}`)
      .join(',')
  );

  let seenStates = '';
  $effect(() => {
    const states = backupStates;
    untrack(() => {
      if (states !== seenStates) {
        const first = seenStates === '';
        seenStates = states;
        if (!first) {
          jobs.invalidatePlan();
          void jobs.reload();
        }
      }
    });
  });

  $effect(() => {
    const key = jobs.evaluationKey();
    if (key === null) {
      return;
    }
    const timer = setTimeout(() => void jobs.evaluate(key), evaluateDelay);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    const wanted = jobs.previewKey();
    if (wanted === null) {
      return;
    }
    const timer = setTimeout(() => void jobs.loadPreview(wanted.key, wanted.request), previewDelay);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    void jobs.list.data;
    void jobs.options.data;
    untrack(() => void jobs.loadHint());
  });

  function leave(): void {
    const target = leaving;
    leaving = null;
    if (target !== null) {
      void jobs.discard().then(() => router.navigate(target));
    }
  }
</script>

{#if leaving !== null}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="jobs-leave-title" bind:this={leaveBar}>
    <div class="stack">
      <strong id="jobs-leave-title">{t('jobs.leave.title')}</strong>
      <span>{t('jobs.leave.text')}</span>
    </div>
    <div class="tb">
      <button type="button" onclick={() => (leaving = null)}>{t('jobs.leave.stay')}</button>
      <button type="button" onclick={leave}>{t('jobs.leave.go')}</button>
    </div>
  </div>
{/if}

<form class="content boxes" aria-label={t('jobs.formLabel')} onsubmit={(event) => event.preventDefault()}>
  <JobsBox {jobs} {page} {canAdminister} />
  <WeekBox {jobs} />
  {#if jobs.selected !== null}
    <EditorBox {jobs} draft={jobs.selected} {canAdminister} />
    <RulesBox {jobs} draft={jobs.selected} {canAdminister} />
    <KeepBox {jobs} draft={jobs.selected} {canAdminister} />
  {/if}
  <GiveBox {jobs} {page} {canOperate} {canAdminister} onsaved={() => void page.loadSource()} />
</form>
