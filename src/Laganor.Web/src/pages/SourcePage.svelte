<script lang="ts">
  import { untrack } from 'svelte';
  import ActionResult from '../components/ActionResult.svelte';
  import ActionsMenu from '../components/ActionsMenu.svelte';
  import FlashResult from '../components/FlashResult.svelte';
  import OperationResult from '../components/OperationResult.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import type { PaneTab } from '../components/pane';
  import SummaryTab from '../components/sourcepage/SummaryTab.svelte';
  import DatabasesTab from '../components/sourcepage/DatabasesTab.svelte';
  import BackupsTab from '../components/sourcepage/BackupsTab.svelte';
  import RunDetail from '../components/sourcepage/RunDetail.svelte';
  import ChecksTab from '../components/sourcepage/ChecksTab.svelte';
  import DrillsTab from '../components/sourcepage/DrillsTab.svelte';
  import JobsTab from '../components/sourcepage/JobsTab.svelte';
  import { api, session } from '../lib/app.svelte';
  import { doneOf, failedOf, runningOf, type OutcomeOf } from '../lib/actionResult';
  import { errorOutcome } from '../lib/errors';
  import { flashOn } from '../lib/flash.svelte';
  import { backupOutcome } from '../lib/operationOutcome';
  import type { Unusual } from '../lib/backups';
  import { useShell } from '../lib/context';
  import { formatBytes } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { engineName } from '../lib/names';
  import { allows } from '../lib/permissions';
  import { progressText } from '../lib/progress.svelte';
  import { hrefFor, paths, router, type SourceTab } from '../lib/router.svelte';
  import { SourcePageState } from '../lib/sourcePage.svelte';
  import type { Tone } from '../lib/tone';

  interface Props {
    id: string;
    tab?: SourceTab;
    runId?: number;
  }

  let { id, tab = 'summary', runId }: Props = $props();

  const data = useShell();
  let page = $state<SourcePageState>(untrack(() => new SourcePageState(id, data, t)));

  $effect(() => {
    const current = id;
    untrack(() => {
      if (page.id !== current) {
        page = new SourcePageState(current, data, t);
      }
      void page.refresh();
    });
  });

  $effect(() => {
    void data.sources.data;
    void data.targets.data;
    void i18n.language;
    untrack(() => void Promise.all([page.loadSource(), page.loadProtection(), page.loadChecks()]));
  });

  const backupStates = $derived(
    (data.operations.data?.items ?? [])
      .filter((operation) => operation.kind === 'backup' && operation.sourceId === id)
      .map((operation) => `${operation.id}:${operation.state}`)
      .join(',')
  );

  let seenStates = '';
  $effect(() => {
    const states = backupStates;
    untrack(() => {
      if (states !== seenStates) {
        seenStates = states;
        void Promise.all([page.loadProtection(), page.loadLatest()]);
      }
    });
  });

  const canOperate = $derived(allows(session.role, 'operate'));
  const canAdminister = $derived(allows(session.role, 'administer'));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const listed = $derived(data.sources.data?.find((entry) => entry.id === id) ?? null);
  const value = $derived(page.source.data ?? listed);
  const protection = $derived(page.protection.data);
  const engine = $derived(value === null ? '' : engineName(value.engine, data.engines.data));
  const running = $derived(page.running(data.operations.data?.items));
  const runningProgress = $derived(running === null ? undefined : data.progress.progress.get(running.id));
  const started = $derived(page.startedOperationId === null ? null : (data.operations.data?.items.find((operation) => operation.id === page.startedOperationId) ?? null));

  const headerState = $derived.by<{ text: string; tone: Tone } | null>(() => {
    if (running !== null) {
      return { text: progressText('backup', runningProgress, t), tone: 'run' };
    }
    if (value === null) {
      return null;
    }
    if (!value.enabled) {
      return { text: t('tone.disabled'), tone: 'none' };
    }
    if (protection === null) {
      return null;
    }
    const last = protection.lastRun ?? null;
    if (last?.outcome === 'failed') {
      return { text: t('source.state.lastFailed'), tone: 'bad' };
    }
    if (last?.outcome === 'completed-with-errors') {
      return { text: t('source.state.lastPartial'), tone: 'warn' };
    }
    if ((protection.lastSuccess ?? null) !== null) {
      return { text: t('source.state.protected'), tone: 'calm' };
    }
    return { text: t('source.state.neverBackedUp'), tone: 'warn' };
  });

  const description = $derived.by(() => {
    if (value === null) {
      return undefined;
    }
    const units = protection?.units.filter((unit) => unit.unitKind === 'database') ?? [];
    if (units.length === 0) {
      return t('source.description', { engine });
    }
    const size = units.reduce((total, unit) => total + unit.plaintextSize, 0);
    return i18n.plural('source.descriptionWithBackups', units.length, { engine, size: formatBytes(size, i18n.language) });
  });

  const base = $derived(hrefFor({ name: 'source', id }));
  const tabs = $derived<PaneTab[]>([
    { label: t('pane.summary'), href: base, current: tab === 'summary' },
    { label: t('source.tab.databases'), href: hrefFor({ name: 'source', id, tab: 'databases' }), current: tab === 'databases' },
    { label: value?.jobCount != null ? t('source.tab.jobsCount', { count: i18n.number(value.jobCount) }) : t('source.tab.jobs'), href: hrefFor({ name: 'source', id, tab: 'jobs' }), current: tab === 'jobs' },
    { label: t('source.tab.backups'), href: hrefFor({ name: 'source', id, tab: 'backups' }), current: tab === 'backups' },
    { label: t('source.tab.drills'), href: hrefFor({ name: 'source', id, tab: 'drills' }), current: tab === 'drills' },
    { label: t('source.tab.checks'), href: hrefFor({ name: 'source', id, tab: 'checks' }), current: tab === 'checks' }
  ]);

  const crumbs = $derived([
    { label: hostName, href: paths.host },
    { label: engine },
    ...(runId === undefined
      ? [{ label: value?.name ?? id }]
      : tab === 'drills'
        ? [{ label: value?.name ?? id, href: hrefFor({ name: 'source', id, tab: 'drills' }) }, { label: t('drill.crumb', { id: runId }) }]
        : [{ label: value?.name ?? id, href: hrefFor({ name: 'source', id, tab: 'backups' }) }, { label: t('run.title', { id: runId }) }])
  ]);

  function confirmText(reason: Unusual): string {
    return t(`backup.confirm.${reason}`);
  }

  function proceed(): void {
    const notice = page.notice;
    if (notice?.kind === 'confirm') {
      void page.backUpNow(notice.reasons, notice.job);
    }
  }

  let confirmingDelete = $state(false);
  let actionBusy = $state(false);
  let actionOf = $state<OutcomeOf | null>(null);
  const actionOutcome = $derived(actionOf === null ? null : actionOf());
  const toolbarCheckOutcome = $derived(page.checkFrom === 'toolbar' && page.checkOf !== null ? page.checkOf() : null);
  const startFailure = $derived.by(() => {
    const notice = page.notice;
    return notice !== null && notice.kind === 'error' && notice.job === undefined ? failedOf(() => t('backup.notStarted'), () => notice.error.title, null, notice.error.code === '' ? null : notice.error.code) : null;
  });
  const startFailureOutcome = $derived(startFailure === null ? null : startFailure());

  function backUp(): void {
    page.startedFrom = 'toolbar';
    void page.backUpNow();
  }

  async function act(action: string): Promise<void> {
    actionOf = null;
    if (action === 'delete') {
      confirmingDelete = true;
      return;
    }
    const current = page.source.data;
    if (current === null) {
      return;
    }
    const on = action === 'enable';
    const name = current.name;
    actionBusy = true;
    actionOf = runningOf(() => t(on ? 'busy.switchingOn' : 'busy.switchingOff'));
    try {
      await api.post(`/sources/${encodeURIComponent(id)}/${on ? 'enable' : 'disable'}`, undefined, { ifMatch: current.version });
      actionOf = doneOf(() => t(on ? 'result.switchedOn' : 'result.switchedOff'), () => t(on ? 'source.switchedOn' : 'source.switchedOff', { name }));
      await Promise.all([page.loadSource(), data.loadInventory()]);
    } catch (error) {
      actionOf = errorOutcome(() => t('result.notChanged'), error, t);
    } finally {
      actionBusy = false;
    }
  }

  async function deleteSource(): Promise<void> {
    const current = page.source.data;
    if (current === null) {
      return;
    }
    const name = current.name;
    actionBusy = true;
    actionOf = null;
    try {
      await api.delete(`/sources/${encodeURIComponent(id)}`, { ifMatch: current.version });
      confirmingDelete = false;
      await data.loadInventory();
      flashOn(paths.host, doneOf(() => t('result.deleted'), () => t('source.deleted', { name })));
      router.navigate(paths.host);
    } catch (error) {
      confirmingDelete = false;
      actionOf = errorOutcome(() => t('result.notDeleted'), error, t);
    } finally {
      actionBusy = false;
    }
  }
</script>

<PaneHeader
  {crumbs}
  title={value?.name ?? id}
  stateText={headerState?.text}
  stateTone={headerState?.tone}
  {description}
  tabsLabel={t('source.sections')}
  tabHref={base}
  {tabs}>
  {#snippet toolbar()}
    {#if canOperate}
      <button type="button" class="pri" disabled={page.starting} onclick={backUp}>{page.starting && page.startedFrom === 'toolbar' && page.notice?.job === undefined ? t('busy.starting') : t('source.backUpNow')}</button>
      <a class="button-link" href={hrefFor({ name: 'restore', id, database: null, backup: null })}>{t('source.restore')}</a>
      <button type="button" disabled={page.checking} onclick={() => void page.runChecks('toolbar')}>{page.checking ? t('source.checksRunning') : t('source.runChecks')}</button>
    {/if}
    {#if canAdminister}
      <a class="button-link" href={hrefFor({ name: 'edit-source', id })}>{t('source.edit')}</a>
      <ActionsMenu
        id="source-actions"
        label={t('source.actions')}
        disabled={value === null || actionBusy}
        actions={[
          { id: value?.enabled ? 'disable' : 'enable', label: value?.enabled ? t('source.switchOff') : t('source.switchOn') },
          { id: 'delete', label: t('source.delete') }
        ]}
        onselect={(action) => void act(action)} />
    {/if}
  {/snippet}
</PaneHeader>

{#if confirmingDelete && value !== null}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="source-delete-text">
    <span id="source-delete-text">{t('source.deleteQuestion', { name: value.name })}</span>
    <div class="tb">
      <button type="button" class="pri" disabled={actionBusy} onclick={() => void deleteSource()}>{actionBusy ? t('busy.deleting') : t('source.deleteConfirm')}</button>
      <button type="button" disabled={actionBusy} onclick={() => (confirmingDelete = false)}>{t('source.deleteKeep')}</button>
    </div>
  </div>
{/if}
{#if actionOutcome !== null}<div class="page-result"><ActionResult outcome={actionOutcome} tasks={false} /></div>{/if}
{#if toolbarCheckOutcome !== null}<div class="page-result"><ActionResult outcome={toolbarCheckOutcome} /></div>{/if}

{#if page.notice !== null && page.notice.job === undefined}
  {const notice = $derived(page.notice)}
  {#if notice.kind === 'blocked'}
    <div class="confirm-bar" role="alert">
      <div class="stack">
        <strong>{t('backup.block.title')}</strong>
        {#each notice.blockers as blocker (blocker.key)}<span>{t(blocker.key, blocker.params)}</span>{/each}
      </div>
      <div class="tb">
        {#if notice.blockers.some((blocker) => blocker.key !== 'backup.block.noKey') && canAdminister}<a class="button-link" href={paths.addTarget}>{t('backup.block.addTarget')}</a>{/if}
        <button type="button" onclick={() => (page.notice = null)}>{t('backup.close')}</button>
      </div>
    </div>
  {:else if notice.kind === 'confirm'}
    <div class="confirm-bar" role="alertdialog" aria-labelledby="bk-confirm-title">
      <div class="stack">
        <strong id="bk-confirm-title">{t('backup.confirm.title')}</strong>
        {#each notice.reasons as reason (reason)}<span>{confirmText(reason)}</span>{/each}
      </div>
      <div class="tb">
        <button type="button" class="pri" disabled={page.starting} onclick={proceed}>{page.starting ? t('busy.starting') : notice.reasons.includes('running') ? t('backup.confirm.restart') : t('backup.confirm.anyway')}</button>
        <button type="button" onclick={() => (page.notice = null)}>{notice.reasons.includes('running') ? t('backup.confirm.keepRunning') : t('backup.confirm.dont')}</button>
      </div>
    </div>
  {:else if page.startedFrom === 'toolbar' && startFailureOutcome !== null}
    <div class="page-result"><ActionResult outcome={startFailureOutcome} tasks={false} /></div>
  {/if}
{:else if started !== null && page.startedJob === null && page.startedFrom === 'toolbar'}
  <div class="page-result">
    <OperationResult operation={started} describe={(operation) => backupOutcome(operation, t)}>
      {#snippet finished()}
        <div class="tb pad">
          {#if started.runId != null}<a class="button-link" href={hrefFor({ name: 'source', id, tab: 'backups', runId: started.runId })}>{t('backup.showRun')}</a>{/if}
          <button type="button" onclick={() => (page.startedOperationId = null)}>{t('backup.close')}</button>
        </div>
      {/snippet}
    </OperationResult>
  </div>
{/if}
<div class="page-result"><FlashResult /></div>
{#if value?.directWrite != null}
  <div class="confirm-bar direct-banner" role="alert">
    <strong>{t('direct.banner', { engine })}</strong>
    <div class="tb"><a class="button-link" href={hrefFor({ name: 'source', id }) + '#direct-write'}>{t('direct.bannerLink')}</a></div>
  </div>
{/if}

{#if tab === 'databases'}
  <DatabasesTab {page} {canOperate} />
{:else if tab === 'jobs'}
  {#key id}<JobsTab {page} {canOperate} {canAdminister} />{/key}
{:else if tab === 'backups' && runId !== undefined}
  {#key runId}<RunDetail {page} {runId} />{/key}
{:else if tab === 'backups'}
  <BackupsTab {page} {canOperate} />
{:else if tab === 'drills'}
  {#key `${id}:${runId ?? ''}`}<DrillsTab {page} {runId} {canOperate} {canAdminister} />{/key}
{:else if tab === 'checks'}
  <ChecksTab {page} {canOperate} {canAdminister} />
{:else}
  <SummaryTab {page} {canOperate} {canAdminister} running={running !== null} />
{/if}
