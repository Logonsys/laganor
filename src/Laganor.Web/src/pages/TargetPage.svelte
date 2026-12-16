<script lang="ts">
  import { untrack } from 'svelte';
  import ActionResult from '../components/ActionResult.svelte';
  import ActionsMenu from '../components/ActionsMenu.svelte';
  import Box from '../components/Box.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import { api, session } from '../lib/app.svelte';
  import { ApiError } from '../lib/api/client';
  import { doneOf, runningOf, type OutcomeOf } from '../lib/actionResult';
  import { describeError, errorOutcome } from '../lib/errors';
  import { flashOn } from '../lib/flash.svelte';
  import { allows } from '../lib/permissions';
  import type { AccessPolicy, Artifact, Page, StorageTarget } from '../lib/api/types';
  import { saveText } from '../lib/download';
  import { isVisible } from '../lib/targetForm';
  import StateMessage from '../components/StateMessage.svelte';
  import { copyTone } from '../lib/backups';
  import { useShell } from '../lib/context';
  import { formatBytes, formatUtc } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { storageKindName } from '../lib/names';
  import { Resource } from '../lib/resource.svelte';
  import { hrefFor, paths, router } from '../lib/router.svelte';
  import { severityTone, targetTone, warningsFor, worst, type Tone } from '../lib/tone';

  interface Props {
    id: string;
  }

  let { id }: Props = $props();

  const data = useShell();
  const target = new Resource<StorageTarget>();
  const artifacts = new Resource<Page<Artifact>>();
  const pageSize = 20;
  let offset = $state(0);
  let loadedId: string | null = null;

  $effect(() => {
    const current = id;
    const from = offset;
    void data.overview.data;
    untrack(() => void artifacts.load(async () => (await api.page<Artifact>('/catalog/artifacts', { offset: from, limit: pageSize }, { targetId: current })).data));
  });

  const sourceNames = $derived(new Map((data.sources.data ?? []).map((source) => [source.id, source.name])));

  $effect(() => {
    const current = id;
    void data.targets.data;
    untrack(() => {
      if (loadedId !== current) {
        loadedId = current;
        target.reset();
        artifacts.reset();
        offset = 0;
      }
      void target.load(async () => (await api.get<StorageTarget>(`/storage-targets/${encodeURIComponent(current)}`)).data);
    });
  });

  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const value = $derived(target.data ?? data.targets.data?.find((entry) => entry.id === id) ?? null);
  const copies = $derived(data.overview.data?.targets.find((entry) => entry.id === id));
  const allWarnings = $derived(data.overview.data?.warnings ?? []);
  const overviewWarnings = $derived(warningsFor('target', id, allWarnings));
  const diagnostics = $derived(target.data?.diagnostics ?? []);

  const headerState = $derived.by<{ text: string; tone: Tone } | null>(() => {
    if (value === null) {
      return null;
    }
    if (!value.enabled) {
      return { text: t('tone.disabled'), tone: 'none' };
    }
    const tone = worst([targetTone(id, allWarnings), ...diagnostics.map((diagnostic) => severityTone(diagnostic.severity))], 'calm');
    return tone === 'calm' ? { text: t('state.enabled'), tone } : { text: t(`tone.${tone}`), tone };
  });

  function secretLabel(name: string): string {
    const field = kindFields.find((item) => item.name === name);
    return field?.label ?? (i18n.has(`secret.${name}`) ? t(`secret.${name}`) : name);
  }

  const shownSecrets = $derived.by(() => {
    const secrets = target.data?.secrets ?? [];
    if (kindFields.length === 0) {
      return secrets;
    }
    const values = Object.fromEntries(Object.entries(target.data?.settings ?? {}).map(([name, setting]) => [name, typeof setting === 'string' || typeof setting === 'boolean' ? setting : String(setting)]));
    return secrets.filter((secret) => kindFields.some((field) => field.name === secret.name && isVisible(field, values)));
  });

  let policy = $state<AccessPolicy | null>(null);
  let policyFailure = $state<string | null>(null);
  let policyCopied = $state(false);

  async function showPolicy(): Promise<void> {
    if (policy !== null) {
      policy = null;
      return;
    }
    policyFailure = null;
    try {
      policy = (await api.get<AccessPolicy>(`/storage-targets/${encodeURIComponent(id)}/access-policy`)).data;
    } catch (error) {
      policyFailure = describeError(error, t).title;
    }
  }

  async function copyPolicy(): Promise<void> {
    if (policy === null) {
      return;
    }
    try {
      await navigator.clipboard.writeText(policy.content);
      policyCopied = true;
      setTimeout(() => (policyCopied = false), 2000);
    } catch {
      policyCopied = false;
    }
  }

  const kindFields = $derived((data.storageKinds.data ?? []).find((kind) => kind.kind === value?.kind)?.description.fields ?? []);

  function settingLabel(name: string): string {
    return kindFields.find((field) => field.name === name)?.label ?? name;
  }

  function settingText(name: string, setting: unknown): string {
    const field = kindFields.find((candidate) => candidate.name === name);
    if (typeof setting === 'boolean') {
      return setting ? t('state.yes') : t('state.no');
    }
    if (field?.kind === 'choice' && typeof setting === 'string') {
      return field.choices.find((choice) => choice.value === setting)?.label ?? setting;
    }
    return typeof setting === 'string' ? setting : JSON.stringify(setting);
  }

  function settingIsCode(name: string, setting: unknown): boolean {
    const field = kindFields.find((candidate) => candidate.name === name);
    return typeof setting !== 'boolean' && field?.kind !== 'choice' && (field === undefined || field.monospace);
  }

  const canAdminister = $derived(allows(session.role, 'administer'));
  let deleting = $state<'plain' | 'force' | null>(null);
  let actionBusy = $state(false);
  let actionOf = $state<OutcomeOf | null>(null);
  const actionOutcome = $derived(actionOf === null ? null : actionOf());

  async function act(action: string): Promise<void> {
    actionOf = null;
    if (action === 'delete') {
      deleting = 'plain';
      return;
    }
    const current = target.data;
    if (current === null) {
      return;
    }
    const on = action === 'enable';
    const name = current.name;
    actionBusy = true;
    actionOf = runningOf(() => t(on ? 'busy.switchingOn' : 'busy.switchingOff'));
    try {
      await api.post(`/storage-targets/${encodeURIComponent(id)}/${on ? 'enable' : 'disable'}`, undefined, { ifMatch: current.version });
      actionOf = doneOf(() => t(on ? 'result.switchedOn' : 'result.switchedOff'), () => t(on ? 'target.switchedOn' : 'target.switchedOff', { name }));
      await Promise.all([target.load(async () => (await api.get<StorageTarget>(`/storage-targets/${encodeURIComponent(id)}`)).data), data.loadInventory()]);
    } catch (error) {
      actionOf = errorOutcome(() => t('result.notChanged'), error, t);
    } finally {
      actionBusy = false;
    }
  }

  async function deleteTarget(force: boolean): Promise<void> {
    const current = target.data;
    if (current === null) {
      return;
    }
    const name = current.name;
    actionBusy = true;
    actionOf = null;
    try {
      await api.delete(`/storage-targets/${encodeURIComponent(id)}`, { ifMatch: current.version, query: force ? { force: true } : undefined });
      deleting = null;
      await data.loadInventory();
      flashOn(paths.targetList, doneOf(() => t('result.deleted'), () => t('target.deleted', { name })));
      router.navigate(paths.targetList);
    } catch (error) {
      if (!force && error instanceof ApiError && error.code === 'storage-target.has-copies') {
        deleting = 'force';
      } else {
        deleting = null;
        actionOf = errorOutcome(() => t('result.notDeleted'), error, t);
      }
    } finally {
      actionBusy = false;
    }
  }
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.storageTargets') }, { label: value?.name ?? id }]}
  title={value?.name ?? id}
  stateText={headerState?.text}
  stateTone={headerState?.tone}
  description={value === null ? undefined : t('target.description', { kind: storageKindName(value.kind, data.storageKinds.data) })}
  tabsLabel={t('target.sections')}
  tabHref={hrefFor({ name: 'target', id })}>
  {#snippet toolbar()}
    {#if canAdminister}
      <a class="button-link" href={hrefFor({ name: 'edit-target', id })}>{t('source.edit')}</a>
      <ActionsMenu
        id="target-actions"
        label={t('source.actions')}
        disabled={value === null || actionBusy}
        actions={[
          { id: value?.enabled ? 'disable' : 'enable', label: value?.enabled ? t('source.switchOff') : t('source.switchOn') },
          { id: 'delete', label: t('target.delete') }
        ]}
        onselect={(action) => void act(action)} />
    {/if}
  {/snippet}
</PaneHeader>

{#if deleting !== null && value !== null}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="target-delete-text">
    <span id="target-delete-text">{deleting === 'force' ? t('target.deleteForceQuestion', { name: value.name }) : t('target.deleteQuestion', { name: value.name })}</span>
    <div class="tb">
      <button type="button" class="pri" disabled={actionBusy} onclick={() => void deleteTarget(deleting === 'force')}>{actionBusy ? t('busy.deleting') : deleting === 'force' ? t('target.deleteForceConfirm') : t('target.deleteConfirm')}</button>
      <button type="button" disabled={actionBusy} onclick={() => (deleting = null)}>{t('source.deleteKeep')}</button>
    </div>
  </div>
{/if}
{#if actionOutcome !== null}<div class="page-result"><ActionResult outcome={actionOutcome} tasks={false} /></div>{/if}

<div class="content boxes">
  <Box title={t('target.general')} status={target.status} error={target.error}>
    {#if target.data !== null}
      {@const item = target.data}
      <dl>
        <dt>{t('field.identifier')}</dt>
        <dd class="mono">{item.id}</dd>
        <dt>{t('target.kind')}</dt>
        <dd>{storageKindName(item.kind, data.storageKinds.data)}</dd>
        <dt>{t('field.state')}</dt>
        <dd>{item.enabled ? t('state.enabled') : t('tone.disabled')}</dd>
        {#each Object.entries(item.settings ?? {}) as [name, setting] (name)}
          <dt class:mono={kindFields.every((field) => field.name !== name)}>{settingLabel(name)}</dt>
          <dd class:mono={settingIsCode(name, setting)}>{settingText(name, setting)}</dd>
        {/each}
        <dt>{t('target.retention')}</dt>
        <dd>
          {#if item.retention && item.retention.keepDaily != null}
            {t('target.retentionTiers', { daily: i18n.number(item.retention.keepDaily ?? 0), weekly: i18n.number(item.retention.keepWeekly ?? 0), monthly: i18n.number(item.retention.keepMonthly ?? 0), yearly: i18n.number(item.retention.keepYearly ?? 0) })}
          {:else if item.retention}
            {item.retention.keepLastPerUnit > 1 ? t('target.retentionPolicy', { days: i18n.number(item.retention.days), keep: i18n.number(item.retention.keepLastPerUnit) }) : i18n.plural('target.retentionDays', item.retention.days)}
          {:else}
            {t('target.retentionDefault')}
          {/if}
        </dd>
        <dt>{t('target.bandwidth')}</dt>
        <dd>{#if item.bandwidthLimitBytesPerSecond != null}<span class="mono">{t('unit.perSecond', { value: formatBytes(item.bandwidthLimitBytesPerSecond, i18n.language) })}</span>{#if item.bandwidthWindow}{' '}{t('target.bandwidthWindow', { days: item.bandwidthWindow.days.map((day) => t(`day.short.${day}`)).join(', '), from: item.bandwidthWindow.from, to: item.bandwidthWindow.to })}{/if}{:else}{t('target.noLimit')}{/if}</dd>
        <dt>{t('target.retry')}</dt>
        <dd>{t('target.retryPolicy', { attempts: i18n.number(item.retry.maxAttempts), initial: i18n.number(item.retry.initialDelaySeconds, 1), max: i18n.number(item.retry.maxDelaySeconds, 1) })}</dd>
        <dt>{t('field.created')}</dt>
        <dd class="mono">{formatUtc(item.createdUtc)}</dd>
        <dt>{t('field.updated')}</dt>
        <dd class="mono">{formatUtc(item.updatedUtc)}</dd>
      </dl>
    {/if}
  </Box>

  <Box title={t('target.secrets')} status={target.status} error={target.error} empty={shownSecrets.length === 0} emptyText={t('target.noSecrets')}>
    <dl>
      {#each shownSecrets as secret (secret.name)}
        <dt>{secretLabel(secret.name)}</dt>
        <dd>{secret.set ? t('secret.set') : t('secret.notSet')}</dd>
      {/each}
    </dl>
  </Box>

  {#if canAdminister && (data.storageKinds.data ?? []).find((kind) => kind.kind === value?.kind)?.description.hasAccessPolicy}
    <Box title={t('target.policy.title')}>
      <p class="msg">{t('target.policy.text')}</p>
      <div class="tb pad">
        <button type="button" aria-expanded={policy !== null} aria-controls="t-target-policy" onclick={() => void showPolicy()}>{policy === null ? t('target.policy.show') : t('target.policy.hide')}</button>
      </div>
      {#if policyFailure !== null}<p class="msg err" role="alert">{policyFailure}</p>{/if}
      {#if policy !== null}
        <div class="fixpanel sep" id="t-target-policy">
          {#if policy.scope}<span class="summary">{t('addTarget.policy.scope')} <span class="mono">{policy.scope}</span></span>{/if}
          <pre class="commands" aria-label={policy.fileName}>{policy.content}</pre>
          {#if policy.notes.length > 0}
            <ol>
              {#each policy.notes as note, index (index)}<li>{note}</li>{/each}
            </ol>
          {/if}
          <div class="tb">
            <button type="button" onclick={() => void copyPolicy()}>{policyCopied ? t('addTarget.policy.copied') : t('addTarget.policy.copy')}</button>
            <button type="button" onclick={() => policy !== null && saveText(policy.fileName, policy.content, policy.mediaType)}>{t('addTarget.policy.download')}</button>
          </div>
        </div>
      {/if}
    </Box>
  {/if}

  <Box title={t('target.copies')} status={data.overview.status} error={data.overview.error} empty={copies === undefined} emptyText={t('target.noCopyData')}>
    {#if copies !== undefined}
      <dl>
        <dt>{t('copies.committed')}</dt>
        <dd class="mono">{i18n.number(copies.committedCopies)}</dd>
        <dt>{t('copies.failed')}</dt>
        <dd class="mono" class:tx-warn={copies.failedCopies > 0}>{i18n.number(copies.failedCopies)}</dd>
        <dt>{t('copies.missing')}</dt>
        <dd class="mono" class:tx-bad={copies.missingCopies > 0}>{i18n.number(copies.missingCopies)}</dd>
        <dt>{t('target.used')}</dt>
        <dd>{formatBytes(copies.storedBytes, i18n.language)}</dd>
      </dl>
    {/if}
  </Box>

  <section class="box wide" aria-label={t('target.backups')}>
    <h2>{t('target.backups')}{#if artifacts.data !== null}<span>{i18n.plural('target.backupsCount', artifacts.data.total)}</span>{/if}</h2>
    {#if artifacts.data === null}
      <StateMessage status={artifacts.status} error={artifacts.error} />
    {:else if artifacts.data.total === 0}
      <p class="msg">{t('target.noBackups')}</p>
    {:else}
      {@const list = artifacts.data}
      <table>
        <thead>
          <tr>
            <th scope="col">{t('backups.taken')}</th>
            <th scope="col">{t('host.source')}</th>
            <th scope="col">{t('backups.database')}</th>
            <th scope="col">{t('backups.kind')}</th>
            <th scope="col" class="num">{t('backups.size')}</th>
            <th scope="col" class="num">{t('target.storedHere')}</th>
            <th scope="col">{t('target.copyHere')}</th>
            <th scope="col">{t('run.locked')}</th>
          </tr>
        </thead>
        <tbody>
          {#each list.items as artifact (artifact.id)}
            {@const copy = artifact.copies.find((entry) => entry.targetId === id)}
            <tr>
              <td class="mono">{formatUtc(artifact.startedUtc)}</td>
              <td><a href={hrefFor({ name: 'source', id: artifact.sourceId, tab: 'backups' })}>{sourceNames.get(artifact.sourceId) ?? artifact.sourceId}</a></td>
              <th scope="row" class="mono">{artifact.unit}</th>
              <td>{t(`backups.kindName.${artifact.backupKind}`)}</td>
              <td class="num">{formatBytes(artifact.plaintextSize, i18n.language)}</td>
              <td class="num">{copy !== undefined && copy.ciphertextSize > 0 ? formatBytes(copy.ciphertextSize, i18n.language) : ''}</td>
              <td class="tx-{copy === undefined ? 'none' : copyTone(copy)}">{copy === undefined ? '' : t(`backups.copyState.${copy.state}`)}</td>
              <td>{#if copy?.retainUntilUtc && new Date(copy.retainUntilUtc).getTime() > Date.now()}<span class="mono">{formatUtc(copy.retainUntilUtc)}</span>{:else}<span class="sub">{t('run.notLocked')}</span>{/if}</td>
            </tr>
          {/each}
        </tbody>
      </table>
      <div class="pager">
        <span class="sub">{t('backups.rangeBackups', { from: i18n.number(list.offset + 1), to: i18n.number(list.offset + list.items.length), total: i18n.number(list.total) })}</span>
        <div class="tb">
          <button type="button" disabled={list.offset === 0} onclick={() => (offset = Math.max(0, list.offset - pageSize))}>{t('backups.previous')}</button>
          <button type="button" disabled={list.offset + list.items.length >= list.total} onclick={() => (offset = list.offset + pageSize)}>{t('backups.next')}</button>
        </div>
      </div>
    {/if}
  </section>

  <Box
    title={t('host.warnings')}
    wide
    status={target.status}
    error={target.error}
    empty={diagnostics.length === 0 && overviewWarnings.length === 0}
    emptyText={t('warnings.none')}>
    <table>
      <thead><tr><th scope="col">{t('warnings.severity')}</th><th scope="col">{t('warnings.warning')}</th><th scope="col">{t('target.fix')}</th><th scope="col">{t('target.code')}</th></tr></thead>
      <tbody>
        {#each overviewWarnings as warning, index (index)}
          <tr>
            <td class="tx-{severityTone(warning.severity)}">{t(`severity.${warning.severity}`)}</td>
            <td class="wrap">{warning.message}</td>
            <td></td>
            <td class="mono">{warning.code}</td>
          </tr>
        {/each}
        {#each diagnostics as diagnostic, index (index)}
          <tr>
            <td class="tx-{severityTone(diagnostic.severity)}">{t(`severity.${diagnostic.severity}`)}</td>
            <td class="wrap">{diagnostic.message}</td>
            <td class="wrap">{diagnostic.fix ?? ''}</td>
            <td class="mono">{diagnostic.code}</td>
          </tr>
        {/each}
      </tbody>
    </table>
  </Box>
</div>
