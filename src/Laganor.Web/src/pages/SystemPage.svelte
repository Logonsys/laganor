<script lang="ts">
  import { untrack } from 'svelte';
  import Box from '../components/Box.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import ChannelStates from '../components/notifications/ChannelStates.svelte';
  import RecoveryBox from '../components/system/RecoveryBox.svelte';
  import SupportBundleBox from '../components/system/SupportBundleBox.svelte';
  import TransferBox from '../components/system/TransferBox.svelte';
  import UpdatesBox from '../components/system/UpdatesBox.svelte';
  import { api, session } from '../lib/app.svelte';
  import type { Recovery } from '../lib/api/types';
  import { useShell } from '../lib/context';
  import { displayVersion } from '../lib/display';
  import { formatDuration, formatUtc } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { allows } from '../lib/permissions';
  import { Resource } from '../lib/resource.svelte';
  import { hrefFor } from '../lib/router.svelte';

  const data = useShell();
  const administrator = $derived(allows(session.role, 'administer'));
  const recovery = new Resource<Recovery>();

  async function loadRecovery(): Promise<void> {
    await recovery.load(async () => (await api.get<Recovery>('/system/recovery')).data);
  }

  async function recoveryChanged(): Promise<void> {
    await Promise.all([loadRecovery(), data.loadInventory()]);
  }

  $effect(() => {
    if (administrator) {
      untrack(() => void loadRecovery());
    }
  });
  const system = $derived(data.system);
  const info = $derived(system.data);
  const hostName = $derived(info?.hostName ?? t('tree.server'));
  const sourceNames = $derived(new Map((data.sources.data ?? []).map((source) => [source.id, source.name])));
  const problems = $derived(
    info === null
      ? 0
      : [!info.dataDirectory.private.ok, !info.dataDirectory.staging.ok, !info.database.current, info.vault.errorCode != null].filter(Boolean).length
  );

  const days = (count: number): string => t('duration.days', { count });
  const yesNo = (value: boolean): string => (value ? t('state.yes') : t('state.no'));
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.administration') }, { label: t('tree.system') }]}
  title={t('tree.system')}
  stateText={info === null ? undefined : problems > 0 ? i18n.plural('system.problems', problems) : t('system.healthy')}
  stateTone={problems > 0 ? 'warn' : 'calm'}
  description={info === null ? undefined : `${info.product} ${displayVersion(info.version)}`}
  tabsLabel={t('system.sections')}
  tabHref={hrefFor({ name: 'system' })} />

<div class="content boxes system">
  <Box title={t('system.general')} status={system.status} error={system.error}>
    {#if info !== null}
      <dl>
        <dt>{t('system.product')}</dt>
        <dd>{info.product}</dd>
        <dt>{t('system.version')}</dt>
        <dd class="mono">{info.version}</dd>
        <dt>{t('system.license')}</dt>
        <dd>{t('system.licenseText')} <a href={info.sourceUrl} rel="noopener noreferrer" target="_blank">{t('system.sourceCode')}</a></dd>
        <dt>{t('system.hostName')}</dt>
        <dd class="mono">{info.hostName}</dd>
        <dt>{t('system.runMode')}</dt>
        <dd class="mono">{info.runMode}</dd>
        <dt>{t('system.started')}</dt>
        <dd class="mono">{formatUtc(info.startedUtc)}</dd>
        <dt>{t('system.uptime')}</dt>
        <dd class="mono">{formatDuration(info.uptimeSeconds, days)}</dd>
        <dt>{t('tree.notifications')}</dt>
        <dd><ChannelStates channels={data.notificationChannels.data} /></dd>
      </dl>
    {/if}
  </Box>

  <UpdatesBox {administrator} runMode={info?.runMode ?? null} onchecked={() => void data.refreshOverview()} />

  <Box title={t('system.dataDirectory')} status={system.status} error={system.error}>
    {#if info !== null}
      {const directories = $derived(info.dataDirectory)}
      <dl>
        <dt>{t('system.root')}</dt>
        <dd class="mono">{directories.root}</dd>
        {#each [{ label: t('system.private'), check: directories.private }, { label: t('system.staging'), check: directories.staging }] as entry (entry.label)}
          <dt>{entry.label}</dt>
          <dd>
            <span class="mono">{entry.check.path}</span><br />
            {#if entry.check.ok}{t('system.checkPassed')}{:else}<span class="tx-warn">{t('system.checkFailed')}</span>{#if entry.check.findings.length > 0}: <span class="mono">{entry.check.findings.join(', ')}</span>{/if}{/if}
          </dd>
        {/each}
      </dl>
    {/if}
  </Box>

  <Box title={t('system.database')} status={system.status} error={system.error}>
    {#if info !== null}
      <dl>
        <dt>{t('system.databaseExists')}</dt>
        <dd>{yesNo(info.database.exists)}</dd>
        <dt>{t('system.databaseCurrent')}</dt>
        <dd class={{ 'tx-warn': !info.database.current }}>{yesNo(info.database.current)}</dd>
        <dt>{t('system.migrationsApplied')}</dt>
        <dd class="mono">{i18n.number(info.database.appliedMigrations)}</dd>
        <dt>{t('system.migrationsPending')}</dt>
        <dd class="mono">{i18n.number(info.database.pendingMigrations)}</dd>
        <dt>{t('system.latestMigration')}</dt>
        <dd class="mono">{info.database.latestMigration ?? ''}</dd>
      </dl>
    {/if}
  </Box>

  <Box title={t('system.vault')} status={system.status} error={system.error}>
    {#if info !== null}
      <dl>
        <dt>{t('system.vaultExists')}</dt>
        <dd>{yesNo(info.vault.exists)}</dd>
        <dt>{t('system.protector')}</dt>
        <dd class="mono">{info.vault.protector}</dd>
        <dt>{t('system.formatVersion')}</dt>
        <dd class="mono">{info.vault.formatVersion ?? ''}</dd>
        <dt>{t('system.secretCount')}</dt>
        <dd class="mono">{info.vault.secretCount == null ? '' : i18n.number(info.vault.secretCount)}</dd>
        {#if info.vault.errorCode}
          <dt>{t('system.vaultError')}</dt>
          <dd class="mono tx-bad">{info.vault.errorCode}</dd>
        {/if}
        <dt>{t('host.activeKey')}</dt>
        <dd>{#if info.keyring.activeKeyId}<span class="mono">{info.keyring.activeKeyId}</span>{:else}{t('host.noActiveKey')}{/if}</dd>
        <dt>{t('host.keys')}</dt>
        <dd class="mono">{i18n.number(info.keyring.keys)}</dd>
      </dl>
    {/if}
  </Box>

  <Box title={t('system.network')} status={system.status} error={system.error}>
    {#if info !== null}
      {const network = $derived(info.network)}
      <dl>
        <dt>{t('system.listen')}</dt>
        <dd class="mono">{network.listen.join(', ')}</dd>
        <dt>{t('system.reachable')}</dt>
        <dd>{network.reachableFromNetwork ? t('system.reachableYes') : t('system.reachableNo')}</dd>
        <dt>{t('system.tlsMode')}</dt>
        <dd class="mono">{network.tlsMode}</dd>
        <dt>{t('system.trustedProxies')}</dt>
        <dd class="mono">{i18n.number(network.trustedProxies)}</dd>
        {#if network.certificate}
          {const certificate = $derived(network.certificate)}
          <dt>{t('system.certificate')}</dt>
          <dd><span class="mono">{certificate.subject}</span> <span class="sub">({certificate.source})</span></dd>
          <dt>{t('system.fingerprint')}</dt>
          <dd class="mono">{certificate.fingerprintSha256}</dd>
          <dt>{t('system.validFrom')}</dt>
          <dd class="mono">{formatUtc(certificate.notBeforeUtc)}</dd>
          <dt>{t('system.validUntil')}</dt>
          <dd class="mono">{formatUtc(certificate.notAfterUtc)}</dd>
          <dt>{t('system.names')}</dt>
          <dd class="mono">{certificate.names.join(', ')}</dd>
        {/if}
      </dl>
    {/if}
  </Box>

  <Box title={t('system.scheduler')} status={system.status} error={system.error}>
    {#if info !== null}
      {const scheduler = $derived(info.scheduler)}
      <dl>
        <dt>{t('system.schedulerState')}</dt>
        <dd class="mono">{scheduler.state}</dd>
        <dt>{t('system.scheduleEnabled')}</dt>
        <dd class={{ 'tx-warn': !scheduler.scheduleEnabled }}>{yesNo(scheduler.scheduleEnabled)}</dd>
        <dt>{t('system.timeZone')}</dt>
        <dd class="mono">{scheduler.timeZone}</dd>
        <dt>{t('system.runningNow')}</dt>
        <dd>{scheduler.runningServers.length === 0 ? t('protection.none') : scheduler.runningServers.map((id) => sourceNames.get(id) ?? id).join(', ')}</dd>
      </dl>
    {/if}
  </Box>

  <Box
    title={t('system.jobs')}
    wide
    status={system.status}
    error={system.error}
    empty={(info?.scheduler.jobs.length ?? 0) === 0}
    emptyText={t('system.noJobs')}>
    <table>
      <thead><tr><th scope="col">{t('host.source')}</th><th scope="col">{t('jobs.col.job')}</th><th scope="col">{t('source.schedule')}</th><th scope="col">{t('system.timeZone')}</th><th scope="col">{t('system.nextFire')}</th><th scope="col">{t('system.previousFire')}</th></tr></thead>
      <tbody>
        {#each info?.scheduler.jobs ?? [] as job, index (`${job.serverId}/${job.jobId ?? ''}/${index}`)}
          <tr>
            <th scope="row"><a href={hrefFor({ name: 'source', id: job.serverId })}>{sourceNames.get(job.serverId) ?? job.serverId}</a></th>
            <td class="wrap">{job.jobName ?? ''}</td>
            <td class="mono">{job.cron}</td>
            <td class="mono">{job.timeZone}</td>
            <td class="mono">{formatUtc(job.nextFireUtc)}</td>
            <td class="mono">{formatUtc(job.previousFireUtc)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
  </Box>
  {#if administrator}
    <RecoveryBox {recovery} onchanged={recoveryChanged} />
    <TransferBox />
    <SupportBundleBox />
  {/if}
</div>
