<script lang="ts">
  import Box from '../components/Box.svelte';
  import FlashResult from '../components/FlashResult.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import ChannelStates from '../components/notifications/ChannelStates.svelte';
  import { untrack } from 'svelte';
  import type { PaneTab } from '../components/pane';
  import { session } from '../lib/app.svelte';
  import { shortDuration } from '../lib/backups';
  import { useShell } from '../lib/context';
  import { displayVersion, subjectLink } from '../lib/display';
  import { formatBytes, formatDuration, formatUtc } from '../lib/format';
  import { dayBars, daysUntil, firstSteps, hostTabs, percent, sourceRate, withinTarget, type FirstStep, type HostTab } from '../lib/overview';
  import { i18n, t } from '../lib/i18n.svelte';
  import { engineName, storageKindName } from '../lib/names';
  import { allows, canReadKeys } from '../lib/permissions';
  import { hrefFor, paths } from '../lib/router.svelte';
  import { severityTone, sourceTone, targetTone, type Tone } from '../lib/tone';

  interface Props {
    tab: HostTab;
  }

  let { tab }: Props = $props();

  const data = useShell();
  const statistics = $derived(data.statistics);
  const stats = $derived(statistics.data);
  const system = $derived(data.system.data);
  const days = (count: number): string => t('duration.days', { count });
  const seconds = (value: number): string => shortDuration(value * 1000, t, days);
  const show = (...tabs: HostTab[]): boolean => tab === 'summary' || tabs.includes(tab);
  const tabs = $derived<PaneTab[]>(hostTabs.map((name) => ({ label: t(`ov.tab.${name}`), href: hrefFor({ name: 'host', tab: name }), current: name === tab })));

  $effect(() => {
    void data.overview.data;
    untrack(() => void data.refreshStatistics());
  });

  const overview = $derived(data.overview);
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const warnings = $derived(overview.data?.warnings ?? []);
  const state = $derived.by<{ text: string; tone: Tone } | null>(() => {
    if (overview.data === null) {
      return null;
    }
    if (warnings.length === 0) {
      return { text: t('host.noWarnings'), tone: 'calm' };
    }
    const tone: Tone = warnings.some((warning) => warning.severity === 'error') ? 'bad' : 'warn';
    return { text: i18n.plural('topbar.warnings', warnings.length), tone };
  });
  const sourceNames = $derived(new Map((overview.data?.sources ?? []).map((source) => [source.id, source.name])));
  const target = $derived(overview.data === null ? null : withinTarget(overview.data));
  const bars = $derived(stats === null ? [] : dayBars(stats.days));
  const rate = $derived(stats === null ? null : percent(stats.succeededRuns, stats.runs));
  const certificateDays = $derived(daysUntil(system?.network.certificate?.notAfterUtc, new Date()));
  const targetNames = $derived(new Map((overview.data?.targets ?? []).map((target) => [target.id, target.name])));
  const firstStepRows = $derived.by<{ key: string; done: boolean; href: string; action: string }[] | null>(() => {
    const sources = data.sources.data;
    if (overview.data === null || sources === null) {
      return null;
    }
    const { steps, sourceWithoutJob } = firstSteps(overview.data.targets.length, sources);
    const links: Record<FirstStep['key'], { href: string; action: string }> = {
      target: { href: paths.addTarget, action: t('host.firstSteps.addTarget') },
      source: { href: paths.addSource, action: t('host.firstSteps.addSource') },
      job: sourceWithoutJob === null ? { href: '', action: '' } : { href: hrefFor({ name: 'source', id: sourceWithoutJob.id, tab: 'jobs' }), action: t('host.firstSteps.addJob', { source: sourceWithoutJob.name }) }
    };
    return steps.map((step) => ({ ...step, ...links[step.key] }));
  });

  function sourceState(id: string): { text: string; tone: Tone } {
    const entry = overview.data?.sources.find((source) => source.id === id);
    const tone = sourceTone(id, entry, warnings);
    if (tone === 'calm') {
      return { text: entry?.enabled === false ? t('tone.disabled') : t('state.ok'), tone: entry?.enabled === false ? 'none' : 'calm' };
    }
    return { text: t(`tone.${tone}`), tone };
  }

  function targetState(id: string, enabled: boolean): { text: string; tone: Tone } {
    const tone = targetTone(id, warnings);
    if (tone === 'calm') {
      return { text: enabled ? t('state.ok') : t('tone.disabled'), tone: enabled ? 'calm' : 'none' };
    }
    return { text: t(`tone.${tone}`), tone };
  }
</script>

<PaneHeader
  crumbs={[{ label: hostName }]}
  title={hostName}
  stateText={state?.text}
  stateTone={state?.tone}
  description={data.system.data === null ? undefined : t('host.description', { version: displayVersion(data.system.data.version) })}
  tabsLabel={t('host.sections')}
  tabHref={paths.host}
  {tabs}>
  {#snippet toolbar()}
    {#if allows(session.role, 'administer')}<a class="button-link" href={paths.addSource}>{t('host.addSource')}</a><a class="button-link" href={paths.addTarget}>{t('host.addTarget')}</a>{/if}
  {/snippet}
</PaneHeader>

<div class="content boxes">
  <FlashResult />
  {#if tab === 'summary' && firstStepRows !== null && firstStepRows.some((step) => !step.done)}
  <section class="box wide" aria-label={t('host.firstSteps.title')}>
    <h2>{t('host.firstSteps.title')}<span>{t('host.firstSteps.aside', { done: i18n.number(firstStepRows.filter((step) => step.done).length), total: i18n.number(firstStepRows.length) })}</span></h2>
    <table class="fit">
      <thead><tr><th scope="col">{t('host.firstSteps.step')}</th><th scope="col">{t('host.firstSteps.what')}</th><th scope="col">{t('host.firstSteps.state')}</th></tr></thead>
      <tbody>
        {#each firstStepRows as step, index (step.key)}
          <tr>
            <td>{i18n.number(index + 1)}</td>
            <td class="wrap">{t(`host.firstSteps.${step.key}`)}</td>
            <td>
              {#if step.done}
                <span class="tx-calm">{t('host.firstSteps.done')}</span>
              {:else if allows(session.role, 'administer') && step.href !== ''}
                <a href={step.href}>{step.action}</a>
              {:else}
                {t('host.firstSteps.open')}
              {/if}
            </td>
          </tr>
        {/each}
      </tbody>
    </table>
  </section>
  {/if}
  {#if tab === 'summary'}
  <section class="box wide" aria-label={t('ov.figures.title')}>
    <h2>{t('ov.figures.title')}<span>{t('ov.figures.aside')}</span></h2>
    <dl class="figures">
      <div>
        <dt>{t('ov.figures.within')}</dt>
        <dd class={{ 'tx-warn': target !== null && target.within < target.total }}>{target === null ? t('ov.notKnown') : target.total === 0 ? t('ov.noneYet') : `${i18n.number(target.within)} / ${i18n.number(target.total)}`}</dd>
        <dd class="sub">{target === null || target.total === 0 ? t('ov.figures.withinNone') : target.behind.length === 0 ? t('ov.figures.withinAll') : t('ov.figures.withinBehind', { names: target.behind.join(', ') })}</dd>
      </div>
      <div>
        <dt>{t('ov.figures.success', { days: stats?.recentDays ?? 7 })}</dt>
        <dd class={{ 'tx-warn': rate !== null && rate < 100 }}>{stats === null ? t('ov.notKnown') : rate === null ? t('ov.noneYet') : t('ov.percent', { value: i18n.number(rate) })}</dd>
        <dd class="sub">{stats === null || rate === null ? t('ov.figures.successNone') : t('ov.figures.successOf', { succeeded: i18n.number(stats.succeededRuns), runs: i18n.number(stats.runs) })}</dd>
      </div>
      <div>
        <dt>{t('ov.figures.protected')}</dt>
        <dd>{stats === null ? t('ov.notKnown') : stats.protectedUnits === 0 ? t('ov.noneYet') : formatBytes(stats.protectedBytes, i18n.language)}</dd>
        <dd class="sub">{stats === null || stats.protectedUnits === 0 ? t('ov.figures.protectedNone') : stats.growthBytesPerDay == null ? t('ov.figures.growthNone') : t('ov.figures.growth', { size: formatBytes(Math.abs(stats.growthBytesPerDay), i18n.language), sign: stats.growthBytesPerDay < 0 ? '-' : '+', days: stats.growthDays })}</dd>
      </div>
      <div>
        <dt>{t('ov.figures.stored')}</dt>
        <dd>{stats === null ? t('ov.notKnown') : stats.artifacts === 0 ? t('ov.noneYet') : formatBytes(stats.storedBytes, i18n.language)}</dd>
        <dd class={['sub', { 'tx-warn': stats !== null && stats.artifacts > 0 && stats.encryptedArtifacts < stats.artifacts }]}>{stats === null || stats.artifacts === 0 ? t('ov.figures.storedNone') : stats.encryptedArtifacts === stats.artifacts ? t('ov.figures.encryptedAll') : t('ov.figures.encryptedSome', { encrypted: i18n.number(stats.encryptedArtifacts), total: i18n.number(stats.artifacts) })}</dd>
      </div>
      <div>
        <dt>{t('ov.figures.drills', { days: stats?.drillDays ?? 30 })}</dt>
        <dd class={{ 'tx-warn': stats !== null && stats.succeededDrills < stats.drills }}>{stats === null ? t('ov.notKnown') : stats.drills === 0 ? t('ov.noneYet') : `${i18n.number(stats.succeededDrills)} / ${i18n.number(stats.drills)}`}</dd>
        <dd class="sub">{stats?.lastDrillUtc ? t('ov.figures.drillLast', { time: formatUtc(stats.lastDrillUtc) }) : t('ov.figures.drillNone')}</dd>
      </div>
      <div>
        <dt>{t('ov.figures.longest')}</dt>
        <dd>{stats === null ? t('ov.notKnown') : stats.longestRestore == null ? t('ov.noneYet') : seconds(stats.longestRestore.seconds)}</dd>
        <dd class="sub">{stats?.longestRestore == null ? t('ov.figures.longestNone') : `${stats.longestRestore.sourceName} / ${stats.longestRestore.database}${stats.longestRestore.databaseBytes != null ? ', ' + formatBytes(stats.longestRestore.databaseBytes, i18n.language) : ''}`}</dd>
      </div>
    </dl>
  </section>
  {/if}

  {#if tab === 'summary'}
  <Box title={t('host.warnings')} wide status={overview.status} error={overview.error} empty={warnings.length === 0} emptyText={t('warnings.none')}>
    <table>
      <thead><tr><th scope="col">{t('warnings.severity')}</th><th scope="col">{t('warnings.warning')}</th><th scope="col">{t('warnings.subject')}</th></tr></thead>
      <tbody>
        {#each warnings as warning, index (index)}
          {const link = $derived(subjectLink(warning, sourceNames, targetNames, session.role))}
          <tr>
            <td class="tx-{severityTone(warning.severity)}">{t(`severity.${warning.severity}`)}</td>
            <td class="wrap">{warning.message}</td>
            <td>{#if link !== null}{#if link.href !== null}<a href={link.href}>{link.text}</a>{:else}<span class="mono">{link.text}</span>{/if}{/if}</td>
          </tr>
        {/each}
      </tbody>
    </table>
  </Box>
  {/if}

  {#if show('protection')}
  <Box
    title={t('host.sources')}
    aside={overview.data === null ? undefined : i18n.number(overview.data.sources.length)}
    wide
    status={overview.status}
    error={overview.error}>
    {#if (overview.data?.sources.length ?? 0) === 0}
      <p class="msg">{t('host.noSources')}{#if allows(session.role, 'administer')} <a href={paths.addSource}>{t('host.addFirstSource')}</a>{/if}</p>
    {:else}
    <table class="fit">
      <thead>
        <tr>
          <th scope="col">{t('host.source')}</th>
          <th scope="col">{t('host.engine')}</th>
          <th scope="col">{t('host.state')}</th>
          <th scope="col">{t('protection.lastSuccess')}</th>
          <th scope="col">{t('protection.lastFailure')}</th>
          <th scope="col">{t('protection.nextRun')}</th>
          <th scope="col" class="n">{t('ov.sources.rate', { days: stats?.recentDays ?? 7 })}</th>
          <th scope="col" class="n">{t('protection.stored')}</th>
        </tr>
      </thead>
      <tbody>
        {#each overview.data?.sources ?? [] as source (source.id)}
          {const status = $derived(sourceState(source.id))}
          {const runs = $derived(stats === null ? null : sourceRate(stats, source.id))}
          {const full = $derived(source.backupKinds.find((kind) => kind.backupKind === 'full'))}
          <tr>
            <th scope="row"><a href={hrefFor({ name: 'source', id: source.id })}>{source.name}</a></th>
            <td>{engineName(source.engine, data.engines.data)}</td>
            <td class="tx-{status.tone}">{status.text}</td>
            <td class="mono">{full?.lastSuccessUtc ? formatUtc(full.lastSuccessUtc) : t('protection.never')}</td>
            <td class="mono">{full?.lastFailureUtc ? formatUtc(full.lastFailureUtc) : t('protection.none')}</td>
            <td class="mono">{source.nextRunUtc ? formatUtc(source.nextRunUtc) : t('overview.not-scheduled')}</td>
            <td class={['n', { 'tx-warn': runs !== null && runs.succeeded < runs.runs }]}>{stats === null ? t('ov.notKnown') : runs === null ? t('ov.sources.noRuns') : t('ov.sources.rateOf', { succeeded: i18n.number(runs.succeeded), runs: i18n.number(runs.runs) })}</td>
            <td class="n">{formatBytes(source.storedPlaintextBytes, i18n.language)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    {/if}
  </Box>
  {/if}

  {#if show('runs')}
  <section class="box wide" aria-label={t('ov.runs.title')}>
    <h2>{t('ov.runs.title')}<span>{t('ov.runs.aside', { days: stats?.chartDays ?? 14 })}</span></h2>
    {#if stats === null}
      <p class="msg" role="status">{statistics.status === 'error' ? t('ov.notKnown') : t('state.loading')}</p>
    {:else if stats.days.every((day) => day.runs === 0)}
      <p class="msg">{t('ov.runs.none', { days: stats.chartDays })}</p>
    {:else}
      <table class="runchart">
        <caption class="sr-only">{t('ov.runs.caption')}</caption>
        <thead><tr><th scope="col">{t('ov.runs.day')}</th><th scope="col">{t('ov.runs.runs')}</th><th scope="col">{t('ov.runs.failed')}</th></tr></thead>
        <tbody>
          {#each bars as bar (bar.day)}
            <tr>
              <th scope="row" class="mono">{bar.day.slice(5)}</th>
              <td><span class="bar" style:height="{bar.height}%"><span class="bar-bad" style:height="{bar.runs === 0 ? 0 : Math.round((bar.failed / bar.runs) * 100)}%"></span></span><span class="n">{bar.runs === 0 ? '' : i18n.number(bar.runs)}</span></td>
              <td class={{ 'tx-bad': bar.failed > 0 }}>{bar.failed === 0 ? '' : i18n.number(bar.failed)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
      <dl class="sep">
        <dt>{t('ov.runs.duration', { days: stats.recentDays })}</dt>
        <dd>{stats.durations.length === 0 ? t('ov.noneYet') : stats.durations.map((entry) => `${t(`backups.kindName.${entry.kind}`)} ${seconds(entry.averageSeconds)}`).join(', ')}</dd>
        <dt>{t('ov.runs.throughput')}</dt>
        <dd>{stats.throughputBytesPerSecond == null ? t('ov.noneYet') : t('ov.runs.throughputValue', { size: formatBytes(stats.throughputBytesPerSecond, i18n.language) })}{#if stats.throughputBytesPerSecond != null}<span class="sub">{t('ov.runs.throughputBasis', { days: stats.recentDays })}</span>{/if}</dd>
        <dt>{t('ov.runs.failures', { days: stats.recentDays })}</dt>
        <dd class={{ 'tx-bad': stats.failures.length > 0 }}>{stats.failures.length === 0 ? t('ov.runs.noFailures') : stats.failures.map((entry) => `${entry.phase == null ? t('ov.runs.phaseUnknown') : t(`ov.phase.${entry.phase}`)} ${i18n.number(entry.count)}`).join(', ')}</dd>
      </dl>
    {/if}
  </section>
  {/if}

  {#if show('storage')}
  <Box
    wide
    title={t('tree.storageTargets')}
    aside={overview.data === null ? undefined : i18n.number(overview.data.targets.length)}
    status={overview.status}
    error={overview.error}>
    {#if (overview.data?.targets.length ?? 0) === 0}
      <p class="msg">{t('host.noTargets')}{#if allows(session.role, 'administer')} <a href={paths.addTarget}>{t('host.addFirstTarget')}</a>{/if}</p>
    {:else}
    <table class="fit">
      <thead>
        <tr>
          <th scope="col">{t('host.target')}</th>
          <th scope="col">{t('target.kind')}</th>
          <th scope="col">{t('host.state')}</th>
          <th scope="col" class="n">{t('copies.committed')}</th>
          <th scope="col" class="n">{t('copies.failed')}</th>
          <th scope="col" class="n">{t('copies.missing')}</th>
          <th scope="col" class="n">{t('protection.stored')}</th>
          {#if tab === 'storage'}
            <th scope="col" class="n">{t('ov.storage.added', { days: stats?.recentDays ?? 7 })}</th>
            <th scope="col" class="n">{t('ov.storage.removed', { days: stats?.recentDays ?? 7 })}</th>
            <th scope="col">{t('ov.storage.locked')}</th>
          {/if}
        </tr>
      </thead>
      <tbody>
        {#each overview.data?.targets ?? [] as target (target.id)}
          {const status = $derived(targetState(target.id, target.enabled))}
          {const activity = $derived(stats?.targets.find((entry) => entry.targetId === target.id))}
          <tr>
            <th scope="row"><a href={hrefFor({ name: 'target', id: target.id })}>{target.name}</a></th>
            <td>{storageKindName(target.kind, data.storageKinds.data)}</td>
            <td class="tx-{status.tone}">{status.text}</td>
            <td class="n">{i18n.number(target.committedCopies)}</td>
            <td class="n">{i18n.number(target.failedCopies)}</td>
            <td class="n">{i18n.number(target.missingCopies)}</td>
            <td class="n">{formatBytes(target.storedBytes, i18n.language)}</td>
            {#if tab === 'storage'}
              <td class="n">{stats === null ? t('ov.notKnown') : formatBytes(activity?.addedBytes ?? 0, i18n.language)}</td>
              <td class="n">{stats === null ? t('ov.notKnown') : formatBytes(activity?.removedBytes ?? 0, i18n.language)}</td>
              <td>{stats === null ? t('ov.notKnown') : activity == null || activity.lockedCopies === 0 ? t('ov.storage.noLock') : t('ov.storage.lockedUntil', { count: i18n.number(activity.lockedCopies), time: formatUtc(activity.lockedUntilUtc) })}</td>
            {/if}
          </tr>
        {/each}
      </tbody>
    </table>
    {#if tab === 'storage'}<p class="hint padded">{t('ov.storage.capacity')}</p>{/if}
    {/if}
  </Box>
  {/if}

  {#if show('readiness')}
  <section class="box wide" aria-label={t('ov.readiness.title')}>
    <h2>{t('ov.readiness.title')}<span>{t('ov.readiness.aside')}</span></h2>
    {#if stats === null}
      <p class="msg" role="status">{statistics.status === 'error' ? t('ov.notKnown') : t('state.loading')}</p>
    {:else if stats.readiness.length === 0}
      <p class="msg">{t('ov.readiness.none')}</p>
    {:else}
      <table class="fit">
        <thead>
          <tr>
            <th scope="col">{t('host.source')}</th>
            <th scope="col">{t('ov.readiness.last')}</th>
            <th scope="col">{t('ov.readiness.result')}</th>
            <th scope="col" class="n">{t('ov.readiness.measured')}</th>
            <th scope="col" class="n">{t('ov.readiness.longest')}</th>
          </tr>
        </thead>
        <tbody>
          {#each stats.readiness as row (row.sourceId)}
            <tr>
              <th scope="row"><a href={hrefFor({ name: 'source', id: row.sourceId, tab: 'backups' })}>{sourceNames.get(row.sourceId) ?? row.sourceId}</a></th>
              <td class="mono">{formatUtc(row.lastRestoreUtc)}</td>
              <td class={{ 'tx-bad': row.lastOutcome === 'failed', 'tx-warn': row.lastOutcome !== 'failed' && row.lastOutcome !== 'succeeded' }}>{t(`ov.readiness.outcome.${row.lastOutcome ?? 'unknown'}`)}{row.lastWasDrill ? t('ov.readiness.drill') : ''}</td>
              <td class="n">{row.lastSeconds == null ? '' : seconds(row.lastSeconds)}</td>
              <td class="n fold">{row.longest == null ? t('ov.noneYet') : `${seconds(row.longest.seconds)} (${row.longest.database})`}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
  </section>
  {/if}

  {#if show('security')}
  <Box title={t('host.encryption')} wide={tab !== 'summary'} status={overview.status} error={overview.error}>
    {const keys = $derived(overview.data?.keys)}
    {#if keys}
      <dl>
        <dt>{t('host.keyring')}</dt>
        <dd>{keys.keyringAvailable ? t('host.keyringAvailable') : t('host.keyringUnavailable')}</dd>
        <dt>{t('host.activeKey')}</dt>
        <dd>
          {#if keys.activeKeyId}
            {#if canReadKeys(session.role)}<a class="mono" href={hrefFor({ name: 'key', id: keys.activeKeyId })}>{keys.activeKeyId}</a>{:else}<span class="mono">{keys.activeKeyId}</span>{/if}
          {:else}{t('host.noActiveKey')}{/if}
        </dd>
        <dt>{t('host.keys')}</dt>
        <dd class="mono">{i18n.number(keys.keys)}</dd>
        <dt>{t('host.unconfirmedEscrow')}</dt>
        <dd class={['mono', { 'tx-warn': keys.unconfirmedEscrow.length > 0 }]}>{i18n.number(keys.unconfirmedEscrow.length)}</dd>
        <dt>{t('ov.security.encrypted')}</dt>
        <dd>{stats === null ? t('ov.notKnown') : stats.artifacts === 0 ? t('ov.noneYet') : t('ov.security.encryptedOf', { encrypted: i18n.number(stats.encryptedArtifacts), total: i18n.number(stats.artifacts) })}</dd>
        <dt>{t('ov.security.vault')}</dt>
        <dd>{system === null ? t('ov.notKnown') : system.vault.errorCode != null ? system.vault.errorCode : t('ov.security.vaultValue', { protector: system.vault.protector })}</dd>
        <dt>{t('ov.security.certificate')}</dt>
        <dd class={{ 'tx-warn': certificateDays !== null && certificateDays < 30 }}>{system === null ? t('ov.notKnown') : system.network.certificate == null ? t('ov.security.noTls', { mode: system.network.tlsMode }) : t('ov.security.certificateValue', { time: formatUtc(system.network.certificate.notAfterUtc), days: i18n.number(certificateDays ?? 0) })}</dd>
        {#if allows(session.role, 'administer')}
          <dt>{t('ov.security.users')}</dt>
          <dd>{data.userCount.data === null ? t('ov.notKnown') : i18n.number(data.userCount.data)} <a href={hrefFor({ name: 'users', tab: 'users' })}>{t('ov.security.openUsers')}</a></dd>
          <dt>{t('ov.security.audit')}</dt>
          <dd>{t('ov.security.auditNotChecked')} <a href={hrefFor({ name: 'audit' })}>{t('ov.security.openAudit')}</a></dd>
        {/if}
      </dl>
    {/if}
  </Box>
  {/if}

  {#if show('system')}
  <section class={['box', { wide: tab !== 'summary' }]} aria-label={t('tree.system')}>
    <h2>{t('tree.system')}<span><a href={hrefFor({ name: 'system' })}>{t('ov.system.open')}</a></span></h2>
    {#if system === null}
      <p class="msg" role="status">{t('state.loading')}</p>
    {:else}
      <dl>
        <dt>{t('system.version')}</dt>
        <dd class="mono">{displayVersion(system.version)}</dd>
        <dt>{t('system.hostName')}</dt>
        <dd class="mono">{system.hostName}</dd>
        <dt>{t('system.uptime')}</dt>
        <dd class="mono">{formatDuration(system.uptimeSeconds, days)}</dd>
        <dt>{t('system.scheduler')}</dt>
        <dd class={{ 'tx-warn': !system.scheduler.scheduleEnabled }}>{system.scheduler.scheduleEnabled ? i18n.plural('ov.system.jobs', system.scheduler.jobs.length) : t('ov.system.schedulerOff')}</dd>
        <dt>{t('ov.system.free')}</dt>
        <dd>{system.dataDirectory.freeBytes == null ? t('ov.notKnown') : formatBytes(system.dataDirectory.freeBytes, i18n.language)}</dd>
        <dt>{t('tree.notifications')}</dt>
        <dd><ChannelStates channels={data.notificationChannels.data} /></dd>
        <dt>{t('ov.system.checks')}</dt>
        <dd class={{ 'tx-warn': !system.dataDirectory.private.ok || !system.dataDirectory.staging.ok || !system.database.current }}>{system.dataDirectory.private.ok && system.dataDirectory.staging.ok && system.database.current ? t('ov.system.checksOk') : t('ov.system.checksBad')}</dd>
      </dl>
    {/if}
  </section>
  {/if}
</div>
