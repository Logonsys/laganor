<script lang="ts">
  import { tick } from 'svelte';
  import { i18n, t } from '../lib/i18n.svelte';
  import type { Operation, Role } from '../lib/api/types';
  import type { ShellData } from '../lib/data.svelte';
  import { formatDuration, formatUtc, secondsBetween } from '../lib/format';
  import { allows, canReadAudit } from '../lib/permissions';
  import { api } from '../lib/app.svelte';
  import { errorOutcome } from '../lib/errors';
  import { doneOf, type OutcomeOf } from '../lib/actionResult';
  import ActionResult from './ActionResult.svelte';
  import { finishedOperationText } from '../lib/backups';
  import { progressText } from '../lib/progress.svelte';
  import { hrefFor } from '../lib/router.svelte';
  import { operationTone, outcomeTone, subjectLink } from '../lib/display';
  import { severityTone } from '../lib/tone';
  import StateMessage from './StateMessage.svelte';
  import type { DockTab } from './dock';

  interface Props {
    data: ShellData;
    role: Role;
    active: DockTab;
    onselect: (tab: DockTab) => void;
  }

  let { data, role, active, onselect }: Props = $props();

  let tablist = $state<HTMLDivElement | null>(null);
  let confirmCancel = $state<string | null>(null);
  let now = $state(new Date());
  const anyRunning = $derived((data.operations.data?.items ?? []).some((operation) => operation.state === 'running'));

  $effect(() => {
    if (!anyRunning) {
      return;
    }
    const timer = setInterval(() => (now = new Date()), 1000);
    return () => clearInterval(timer);
  });
  let cancelling = $state<string | null>(null);
  let cancelResult = $state<{ id: string; outcomeOf: OutcomeOf } | null>(null);
  const cancelOutcome = $derived(cancelResult === null ? null : cancelResult.outcomeOf());
  const canCancel = $derived(allows(role, 'operate'));
  const cancellable: readonly string[] = ['backup', 'restore', 'globals-restore', 'verify', 'retention', 'sweep', 'rebuild', 'preflight', 'probe', 'download', 'copy'];

  async function cancel(operation: Operation): Promise<void> {
    cancelling = operation.id;
    cancelResult = null;
    const task = (): string => t(`operation.kind.${operation.kind}`);
    try {
      await api.post(`/operations/${encodeURIComponent(operation.id)}/cancel`);
      cancelResult = { id: operation.id, outcomeOf: doneOf(() => t('result.cancelRequested'), () => t('dock.cancelDone', { task: task() })) };
    } catch (error) {
      cancelResult = { id: operation.id, outcomeOf: errorOutcome(() => t('result.notCancelled'), error, t) };
    } finally {
      cancelling = null;
      confirmCancel = null;
    }
    await data.loadOperations();
  }

  function runHref(operation: Operation): string | null {
    if (operation.kind === 'restore' && operation.sourceId != null) {
      return hrefFor({ name: 'source', id: operation.sourceId, tab: 'backups' });
    }
    return operation.kind === 'backup' && operation.sourceId != null && operation.runId != null
      ? hrefFor({ name: 'source', id: operation.sourceId, tab: 'backups', runId: operation.runId })
      : null;
  }

  const warnings = $derived(data.overview.data?.warnings ?? []);
  const tabs = $derived<{ id: DockTab; label: string }[]>([
    { id: 'tasks', label: t('dock.tasks') },
    { id: 'warnings', label: warnings.length > 0 ? t('dock.warningsCount', { count: i18n.number(warnings.length) }) : t('dock.warnings') },
    ...(canReadAudit(role) ? [{ id: 'events' as DockTab, label: t('dock.events') }] : [])
  ]);

  const sourceNames = $derived(new Map((data.sources.data ?? []).map((source) => [source.id, source.name])));
  const targetNames = $derived(new Map((data.targets.data ?? []).map((target) => [target.id, target.name])));

  $effect(() => {
    data.watchAudit(active === 'events');
  });

  async function select(tab: DockTab, focus = false): Promise<void> {
    onselect(tab);
    if (focus) {
      await tick();
      tablist?.querySelector<HTMLButtonElement>(`#dock-tab-${tab}`)?.focus();
    }
  }

  function onKeydown(event: KeyboardEvent): void {
    const index = tabs.findIndex((tab) => tab.id === active);
    let next: number | null = null;
    if (event.key === 'ArrowRight') {
      next = (index + 1) % tabs.length;
    } else if (event.key === 'ArrowLeft') {
      next = (index - 1 + tabs.length) % tabs.length;
    } else if (event.key === 'Home') {
      next = 0;
    } else if (event.key === 'End') {
      next = tabs.length - 1;
    }
    const tab = next === null ? undefined : tabs[next];
    if (tab !== undefined) {
      event.preventDefault();
      void select(tab.id, true);
    }
  }

  function subject(operation: Operation): { text: string; href: string | null } {
    if (operation.sourceId != null) {
      return { text: sourceNames.get(operation.sourceId) ?? operation.sourceId, href: hrefFor({ name: 'source', id: operation.sourceId }) };
    }
    if (operation.targetId != null) {
      return { text: targetNames.get(operation.targetId) ?? operation.targetId, href: hrefFor({ name: 'target', id: operation.targetId }) };
    }
    return { text: operation.artifactId ?? '', href: null };
  }

  function statusText(operation: Operation): string {
    if (operation.state === 'running') {
      const text = progressText(operation.kind, data.progress.progress.get(operation.id), t);
      return operation.cancelRequested ? `${text}, ${t('operation.cancelRequested')}` : text;
    }
    return finishedOperationText(operation, t);
  }

  function duration(operation: Operation, now: Date): string {
    const seconds = secondsBetween(operation.createdUtc, operation.finishedUtc ?? now);
    return seconds === null ? '' : formatDuration(seconds, (count) => t('duration.days', { count }));
  }
</script>

<section class="dock" id="dock" aria-label={t('dock.label')}>
  <div class="dtabs" role="tablist" aria-label={t('dock.label')} tabindex="-1" bind:this={tablist} onkeydown={onKeydown}>
    {#each tabs as tab (tab.id)}
      <button
        type="button"
        role="tab"
        id="dock-tab-{tab.id}"
        aria-selected={tab.id === active}
        aria-controls="dock-panel"
        tabindex={tab.id === active ? 0 : -1}
        onclick={() => select(tab.id)}>{tab.label}</button>
    {/each}
  </div>
  <div class="dpanel" id="dock-panel" role="tabpanel" aria-labelledby="dock-tab-{active}" tabindex="0">
    {#if active === 'tasks'}
      {const page = $derived(data.operations)}
      {#if page.data === null}
        <StateMessage status={page.status} error={page.error} />
      {:else if page.data.items.length === 0}
        <p class="msg">{t('dock.noTasks')}</p>
      {:else}
        <table>
          <thead><tr><th scope="col">{t('dock.task')}</th><th scope="col">{t('dock.target')}</th><th scope="col">{t('dock.status')}</th><th scope="col">{t('dock.initiator')}</th><th scope="col">{t('dock.start')}</th><th scope="col">{t('dock.duration')}</th></tr></thead>
          <tbody>
            {#each page.data.items as operation (operation.id)}
              {const about = $derived(subject(operation))}
              {const progress = $derived(data.progress.progress.get(operation.id))}
              {const detail = $derived(runHref(operation))}
              <tr>
                <th scope="row">{t(`operation.kind.${operation.kind}`)}</th>
                <td>{#if about.href !== null}<a href={about.href}>{about.text}</a>{:else}<span class="mono">{about.text}</span>{/if}{#if operation.jobName}<span class="sub">{t('dock.job', { job: operation.jobName })}</span>{/if}</td>
                <td class="tx-{operationTone(operation)} dstatus">
                  {#if operation.state === 'running' && progress?.percent != null}
                    <span class="pg" role="progressbar" aria-label={t('dock.progress', { task: t(`operation.kind.${operation.kind}`), target: about.text })} aria-valuemin="0" aria-valuemax="100" aria-valuenow={progress.percent}><b style:width="{progress.percent}%"></b></span>
                  {/if}{#if detail !== null && operation.state !== 'running'}<a class="tx-{operationTone(operation)}" href={detail}>{statusText(operation)}</a>{:else}{statusText(operation)}{/if}
                  {#if operation.state === 'running' && canCancel && !operation.cancelRequested && cancellable.includes(operation.kind)}
                    {#if confirmCancel === operation.id}
                      <span class="dconfirm" role="alertdialog" aria-label={t('dock.cancelQuestion', { task: t(`operation.kind.${operation.kind}`) })}>
                        <span>{t('dock.cancelQuestion', { task: t(`operation.kind.${operation.kind}`) })}</span>
                        <span class="tb"><button type="button" class="pri" disabled={cancelling === operation.id} onclick={() => void cancel(operation)}>{cancelling === operation.id ? t('busy.cancelling') : t('dock.cancelConfirm')}</button><button type="button" disabled={cancelling === operation.id} onclick={() => (confirmCancel = null)}>{t('dock.cancelKeep')}</button></span>
                      </span>
                    {:else}
                      <span class="tb dcancel"><button type="button" onclick={() => { confirmCancel = operation.id; cancelResult = null; }}>{t('dock.cancel')}</button></span>
                    {/if}
                  {/if}
                  {#if cancelResult?.id === operation.id}<ActionResult outcome={cancelOutcome} tasks={false} />{/if}
                </td>
                <td class="mono">{operation.startedBy}</td>
                <td class="mono">{formatUtc(operation.createdUtc)}</td>
                <td class="mono">{duration(operation, now)}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    {:else if active === 'warnings'}
      {const overview = $derived(data.overview)}
      {#if overview.data === null}
        <StateMessage status={overview.status} error={overview.error} />
      {:else if warnings.length === 0}
        <p class="msg">{t('warnings.none')}</p>
      {:else}
        <table>
          <thead><tr><th scope="col">{t('warnings.severity')}</th><th scope="col">{t('warnings.warning')}</th><th scope="col">{t('warnings.subject')}</th></tr></thead>
          <tbody>
            {#each warnings as warning, index (index)}
              {const link = $derived(subjectLink(warning, sourceNames, targetNames, role))}
              <tr>
                <td class="tx-{severityTone(warning.severity)}">{t(`severity.${warning.severity}`)}</td>
                <td class="wrap">{warning.message}</td>
                <td>{#if link !== null}{#if link.href !== null}<a href={link.href}>{link.text}</a>{:else}<span class="mono">{link.text}</span>{/if}{/if}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    {:else if active === 'events'}
      {const audit = $derived(data.audit)}
      {#if audit.data === null}
        <StateMessage status={audit.status} error={audit.error} />
      {:else if audit.data.items.length === 0}
        <p class="msg">{t('events.none')}</p>
      {:else}
        <table>
          <thead><tr><th scope="col">{t('events.time')}</th><th scope="col">{t('events.action')}</th><th scope="col">{t('events.actor')}</th><th scope="col">{t('events.target')}</th><th scope="col">{t('events.outcome')}</th><th scope="col">{t('events.address')}</th></tr></thead>
          <tbody>
            {#each audit.data.items as record (record.sequence)}
              <tr>
                <td class="mono">{formatUtc(record.occurredUtc)}</td>
                <th scope="row" class="mono">{record.action}</th>
                <td class="mono">{record.actorName}</td>
                <td class="mono">{record.targetType != null ? `${record.targetType}${record.targetId != null ? ' ' + record.targetId : ''}` : ''}</td>
                <td class="tx-{outcomeTone(record.outcome)}">{t(`audit.outcome.${record.outcome}`)}</td>
                <td class="mono">{record.sourceAddress ?? ''}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    {/if}
  </div>
</section>
