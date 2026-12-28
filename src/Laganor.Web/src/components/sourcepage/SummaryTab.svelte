<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import Box from '../Box.svelte';
  import OperationResult from '../OperationResult.svelte';
  import DirectWriteBox from './DirectWriteBox.svelte';
  import TargetsEditor from './TargetsEditor.svelte';
  import { failedOf, type OutcomeOf } from '../../lib/actionResult';
  import { backupOutcome } from '../../lib/operationOutcome';
  import { failureReason, itemTone, outcomeTone, restorePointStrip, storedOn } from '../../lib/backups';
  import { useShell } from '../../lib/context';
  import { formatBytes, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { engineName } from '../../lib/names';
  import { hrefFor, paths } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';

  interface Props {
    page: SourcePageState;
    canOperate: boolean;
    canAdminister: boolean;
    running: boolean;
  }

  let { page, canOperate, canAdminister, running }: Props = $props();

  const data = useShell();
  const source = $derived(page.source.data);
  const protection = $derived(page.protection.data);
  const checks = $derived(page.checks.data?.summary ?? null);
  const latest = $derived(page.latest.data?.items[0] ?? null);
  const directCapable = $derived(source !== null && (source.directWrite != null || (data.engines.data ?? []).some((engine) => engine.id === source.engine && engine.supportsDirectWrite === true)));
  const usable = $derived(protection?.targets.filter((target) => target.usable) ?? []);
  const strip = $derived(restorePointStrip(protection?.recent ?? [], new Date(protection?.generatedUtc ?? Date.now())));
  let editing = $state(false);
  let targetsOf = $state<OutcomeOf | null>(null);
  const targetsOutcome = $derived(targetsOf === null ? null : targetsOf());
  const fromHere = $derived(page.startedFrom === 'tab' && page.startedJob === null);
  const started = $derived(fromHere && page.startedOperationId !== null ? (data.operations.data?.items.find((operation) => operation.id === page.startedOperationId) ?? null) : null);
  const startFailure = $derived.by(() => {
    const notice = page.notice;
    return fromHere && notice !== null && notice.kind === 'error' && notice.job === undefined ? failedOf(() => t('backup.notStarted'), () => notice.error.title, null, notice.error.code === '' ? null : notice.error.code) : null;
  });
  const startFailureOutcome = $derived(startFailure === null ? null : startFailure());

  function backUp(): void {
    page.startedFrom = 'tab';
    void page.backUpNow();
  }

  function itemResult(status: string | null | undefined): string {
    return t(`backups.status.${status ?? 'success'}`);
  }
</script>

{#snippet startResult()}
  {#if startFailureOutcome !== null}
    <ActionResult outcome={startFailureOutcome} tasks={false} />
  {:else if started !== null}
    {const runId = $derived(started.runId)}
    <OperationResult operation={started} describe={(operation) => backupOutcome(operation, t)}>
      {#snippet finished()}
        <div class="tb pad">
          {#if runId != null}<a class="button-link" href={hrefFor({ name: 'source', id: page.id, tab: 'backups', runId })}>{t('backup.showRun')}</a>{/if}
          <button type="button" onclick={() => (page.startedOperationId = null)}>{t('backup.close')}</button>
        </div>
      {/snippet}
    </OperationResult>
  {/if}
{/snippet}

<div class="content boxes">
  {#if latest !== null}
    {const href = $derived(latest.runId != null ? hrefFor({ name: 'source', id: page.id, tab: 'backups', runId: latest.runId }) : null)}
    <Box title={t('summary.latest')} aside={formatUtc(latest.startedUtc)} wide>
      <p class="msg">
        <span class="tx-{outcomeTone(latest.outcome)} strong">{latest.outcome != null ? t(`run.outcome.${latest.outcome}`) : t('backups.noRun')}</span>
        {#if latest.failure}<span>{' '}{latest.failure.message}</span>{/if}
        {#if href !== null}{' '}<a {href}>{t('summary.showRun')}</a>{/if}
      </p>
      {@render startResult()}
      {#if latest.items.length > 0}
        <table>
          <thead><tr><th scope="col">{t('backups.database')}</th><th scope="col">{t('backups.result')}</th><th scope="col">{t('summary.writtenTo')}</th><th scope="col" class="num">{t('backups.size')}</th></tr></thead>
          <tbody>
            {#each latest.items as item, index (index)}
              {const where = $derived(storedOn(item))}
              <tr>
                <th scope="row" class="mono">{item.unit}</th>
                <td class="tx-{itemTone(item)} strong">{itemResult(item.status)}</td>
                <td class="wrap">{#if where.length > 0}{where.join(', ')}{:else}<span class="tx-bad">{failureReason(item) ?? t('summary.nothingWritten')}</span>{/if}{#if item.status === 'partial'}<span class="sub block">{failureReason(item) ?? ''}</span>{/if}</td>
                <td class="num">{item.plaintextSize != null ? formatBytes(item.plaintextSize, i18n.language) : ''}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
      {#if latest.retentionError}<p class="msg warn">{latest.retentionError.message}</p>{/if}
    </Box>
  {:else if page.latest.status === 'ready' && !running}
    <Box title={t('summary.first')} wide>
      {#if protection !== null}
        <p class="msg">{t('summary.neverBackedUp')}{' '}
          {#if source?.directWrite != null}
            <span class="tx-bad strong">{t('summary.firstDirect', { engine: engineName(source.engine, data.engines.data), target: protection.targets.find((target) => target.id === source.directWrite?.targetId)?.name ?? source.directWrite.targetId })}</span>
          {:else if usable.length > 0}
            {t('summary.firstWhere', { targets: usable.map((target) => target.name).join(', ') })}
          {:else}
            <span class="tx-warn strong">{t('summary.noUsableTarget')}</span>
            {#if canAdminister}{' '}<a href={paths.addTarget}>{t('backup.block.addTarget')}</a>{/if}
          {/if}
        </p>
      {/if}
      {#if canOperate}
        <div class="tb pad"><button type="button" class="pri" disabled={page.starting} onclick={backUp}>{page.starting && page.startedFrom === 'tab' ? t('busy.starting') : t('source.backUpNow')}</button></div>
      {/if}
      {@render startResult()}
    </Box>
  {/if}

  <Box title={t('source.general')} status={page.source.status} error={page.source.error}>
    {#if source !== null}
      <dl class="terms">
        <dt>{t('source.engine')}</dt>
        <dd>{engineName(source.engine, data.engines.data)}</dd>
        <dt>{t('source.host')}</dt>
        <dd class="mono">{source.connection.host}{source.connection.port != null ? `:${source.connection.port}` : ''}</dd>
        <dt>{t('summary.signIn')}</dt>
        <dd>{#if source.connection.userName}<span class="mono">{source.connection.userName}</span>{:else}{t('summary.serviceAccount')}{/if}</dd>
        <dt>{t('source.databases')}</dt>
        <dd>
          {t(`source.selection.${source.databases.mode}`)}{#if source.databases.mode === 'explicit-list' && source.databases.include.length > 0}: <span class="mono">{source.databases.include.join(', ')}</span>{/if}
          {#if source.databases.exclude.length > 0}<span class="sub block">{t('source.excluded')} <span class="mono">{source.databases.exclude.join(', ')}</span></span>{/if}
        </dd>
        {#if source.serverStagingDirectory}
          <dt>{t('summary.stagingServer')}</dt>
          <dd class="mono path">{source.serverStagingDirectory}</dd>
        {/if}
        <dt>{t('summary.stagingAgent')}</dt>
        <dd>{#if source.stagingDirectory}<span class="mono path">{source.stagingDirectory}</span>{:else}{t('summary.stagingDefault')}{/if}</dd>
        <dt>{t('summary.checks')}</dt>
        <dd>
          {#if checks === null}
            {t('summary.checksNotRun')}
          {:else}
            <span class={{ 'tx-bad': checks.errors > 0, strong: checks.errors > 0 }}>{i18n.plural('summary.checksPassed', checks.passed)}{#if checks.errors > 0}, {i18n.plural('summary.checksFailed', checks.errors)}{/if}{#if checks.unacknowledged > 0}, {i18n.plural('summary.checksWarnings', checks.unacknowledged)}{/if}</span>, {t('summary.lastRun')} <span class="mono">{formatUtc(checks.runUtc)}</span>
          {/if}
          {' '}<a href={hrefFor({ name: 'source', id: page.id, tab: 'checks' })}>{t('summary.openChecks')}</a>
        </dd>
        <dt>{t('field.state')}</dt>
        <dd>{source.enabled ? t('state.enabled') : t('tone.disabled')}</dd>
      </dl>
    {/if}
  </Box>

  <Box title={t('source.protection')} status={page.protection.status} error={page.protection.error}>
    {#if protection !== null}
      {const last = $derived(protection.lastRun ?? null)}
      <dl class="terms">
        <dt>{t('protection.latest')}</dt>
        <dd>{#if protection.latestRestorePointUtc}<span class="mono">{formatUtc(protection.latestRestorePointUtc)}</span>{:else}{t('protection.noneYet')}{/if}</dd>
        <dt>{t('protection.earliest')}</dt>
        <dd>{#if protection.earliestRestorePointUtc}<span class="mono">{formatUtc(protection.earliestRestorePointUtc)}</span>{:else}{t('protection.noneYet')}{/if}</dd>
        <dt>{t('protection.points')}</dt>
        <dd>{#if protection.restorePoints > 0}{i18n.plural('protection.pointsCount', protection.restorePoints, { size: formatBytes(protection.storedBytes, i18n.language) })}{:else}{t('protection.noneYet')}{/if}</dd>
        <dt>{t('protection.targets')}</dt>
        <dd>
          {#if protection.targets.length === 0}
            <span class="tx-warn">{t('protection.noTargets')}</span>
          {:else}
            {#each protection.targets as target, index (target.id)}
              {#if index > 0}, {/if}<a href={hrefFor({ name: 'target', id: target.id })}>{target.name}</a>{#if !target.usable}{' '}<span class="tx-warn">({target.problem?.message ?? t('protection.unusable')})</span>{/if}
            {/each}
          {/if}
          <span class="sub block">{protection.allTargets ? t('protection.allTargetsHint') : t('protection.pickedTargetsHint')}</span>
          {#if usable.length === 0 && canAdminister}<a href={paths.addTarget}>{t('backup.block.addTarget')}</a>{/if}
          {#if canAdminister && !editing}<span class="tb below"><button type="button" onclick={() => { editing = true; targetsOf = null; }}>{t('protection.changeTargets')}</button></span>{/if}
        </dd>
        <dt>{t('protection.key')}</dt>
        <dd>
          {#if source?.directWrite != null}
            <a class="tx-bad strong" href="#direct-write">{t('protection.directWrite')}</a>
          {:else if !protection.encryptionEnabled}
            <span class="tx-warn">{t('protection.encryptionOff')}</span>
          {:else if protection.activeKeyId}
            <span class="mono">{protection.activeKeyId}</span>
          {:else}
            <span class="tx-bad strong">{t('protection.noKey')}</span>
          {/if}
        </dd>
        <dt>{t('protection.lastResult')}</dt>
        <dd>
          {#if last === null}
            {t('protection.notYet')}
          {:else}
            <a class="tx-{outcomeTone(last.outcome)} strong" href={hrefFor({ name: 'source', id: page.id, tab: 'backups', runId: last.id })}>{t(`run.outcome.${last.outcome}`)}</a>, <span class="mono">{formatUtc(last.startedUtc)}</span>
            {#if last.reason && last.outcome !== 'succeeded'}<span class="sub block">{last.reason.message}</span>{/if}
          {/if}
        </dd>
      </dl>
      {#if editing && source !== null}
        <TargetsEditor {page} {source} onclose={() => (editing = false)} onsaved={(outcomeOf) => { editing = false; targetsOf = outcomeOf; }} />
      {/if}
      <ActionResult outcome={targetsOutcome} tasks={false} />
    {/if}
  </Box>

  {#if directCapable && source !== null}
    <DirectWriteBox {page} {source} {canAdminister} />
  {/if}

  <section class="box wide" aria-label={t('strip.label')}>
    <h2>{t('strip.title')}<span>{t('strip.aside')}</span></h2>
    <div class="chart">
      <div class="plot">
        <div class="lane">
          <span>{t('strip.full')}</span>
          <i role="img" aria-label={i18n.plural('strip.fullCount', strip.ticks.length)}>
            {#each strip.ticks as tick, index (index)}<b style:left="{tick.left}%" title={tick.label}></b>{/each}
          </i>
        </div>
        <div class="axis mono"><span></span><div>{#each strip.axis as label, index (index)}<span>{label}</span>{/each}</div></div>
      </div>
      {#if strip.ticks.length === 0}<p class="msg">{t('strip.none')}</p>{/if}
    </div>
  </section>
</div>
