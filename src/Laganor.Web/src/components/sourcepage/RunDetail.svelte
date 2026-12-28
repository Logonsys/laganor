<script lang="ts">
  import { untrack } from 'svelte';
  import Box from '../Box.svelte';
  import { api } from '../../lib/app.svelte';
  import type { BackupGroup, Reason } from '../../lib/api/types';
  import { copyTone, itemTone, outcomeTone, retentionLines, unitReason } from '../../lib/backups';
  import { formatBytes, formatDuration, formatUtc, secondsBetween } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { Resource } from '../../lib/resource.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';

  interface Props {
    page: SourcePageState;
    runId: number;
  }

  let { page, runId }: Props = $props();

  const run = new Resource<BackupGroup>();
  let open = $state<string[]>([]);

  $effect(() => {
    const path = `/sources/${encodeURIComponent(page.id)}/runs/${runId}`;
    void i18n.language;
    untrack(() => void run.load(async () => (await api.get<BackupGroup>(path)).data));
  });

  const value = $derived(run.data);
  const days = (count: number): string => t('duration.days', { count });

  function toggle(key: string): void {
    open = open.includes(key) ? open.filter((item) => item !== key) : [...open, key];
  }

  function phase(name: string | null | undefined): string {
    return name == null ? '' : t(`phase.backup.${name}`);
  }
</script>

{#snippet reason(value: Reason | null | undefined, key: string)}
  {#if value}
    <span>{value.message}</span>
    {#if value.fix}<span class="sub block">{value.fix}</span>{/if}
    {#if value.detail}
      <span class="tb inline"><button type="button" aria-expanded={open.includes(key)} aria-controls="d-{key}" onclick={() => toggle(key)}>{open.includes(key) ? t('run.hideDetail') : t('run.showDetail')}</button></span>
      {#if open.includes(key)}<span class="mono technical block" id="d-{key}">{value.code}: {value.detail}</span>{:else}<span id="d-{key}" hidden></span>{/if}
    {:else}
      <span class="sub mono block">{value.code}</span>
    {/if}
  {/if}
{/snippet}

<div class="content boxes">
  <Box title={t('run.title', { id: runId })} status={run.status} error={run.error}>
    {#if value !== null}
      {const seconds = $derived(secondsBetween(value.startedUtc, value.finishedUtc))}
      <dl>
        <dt>{t('run.outcome')}</dt>
        <dd>{#if value.outcome != null}<span class="tx-{outcomeTone(value.outcome)} strong">{t(`run.outcome.${value.outcome}`)}</span>{/if}</dd>
        {#if value.failure}
          <dt>{t('run.reason')}</dt>
          <dd>{@render reason(value.failure, 'run')}</dd>
        {/if}
        <dt>{t('run.started')}</dt>
        <dd class="mono">{formatUtc(value.startedUtc)}</dd>
        <dt>{t('run.finished')}</dt>
        <dd class="mono">{formatUtc(value.finishedUtc)}</dd>
        <dt>{t('run.duration')}</dt>
        <dd>{seconds === null ? '' : formatDuration(seconds, days)}</dd>
        <dt>{t('run.startedBy')}</dt>
        <dd>{#if value.startedBy}<span class="mono">{value.startedBy}</span>{:else if value.trigger === 'scheduled'}{t('backups.bySchedule')}{:else}{t('run.unknown')}{/if}</dd>
        <dt>{t('run.retention')}</dt>
        <dd>{#if value.retentionError}<span class="tx-warn">{value.retentionError.message}</span>{:else if value.outcome === 'cancelled' || value.failure}{t('run.retentionSkipped')}{:else}{t('run.retentionApplied')}{/if}</dd>
      </dl>
    {/if}
  </Box>

  <Box title={t('run.summary')} status={run.status} error={run.error}>
    {#if value !== null}
      {const stored = $derived(value.items.filter((item) => item.status === 'success').length)}
      {const partial = $derived(value.items.filter((item) => item.status === 'partial').length)}
      {const failed = $derived(value.items.filter((item) => item.status === 'failed').length)}
      {const skipped = $derived(value.items.filter((item) => item.status === 'skipped').length)}
      <dl>
        <dt>{t('run.databases')}</dt>
        <dd>{i18n.plural('run.databasesCount', value.items.length)}</dd>
        <dt>{t('run.stored')}</dt>
        <dd>{i18n.number(stored)}</dd>
        <dt>{t('run.partial')}</dt>
        <dd class={{ 'tx-warn': partial > 0 }}>{i18n.number(partial)}</dd>
        <dt>{t('run.failed')}</dt>
        <dd class={{ 'tx-bad': failed > 0 }}>{i18n.number(failed)}</dd>
        {#if skipped > 0}
          <dt>{t('run.skipped')}</dt>
          <dd>{i18n.number(skipped)}</dd>
        {/if}
      </dl>
      <p class="msg"><a href={hrefFor({ name: 'source', id: page.id, tab: 'backups' })}>{t('run.allBackups')}</a></p>
    {/if}
  </Box>

  {#if value !== null}
    <section class="box wide" aria-label={t('run.databasesTitle')}>
      <h2>{t('run.databasesTitle')}</h2>
      {#if value.items.length === 0}
        <p class="msg">{t('backups.nothingInRun')}</p>
      {:else}
        {const failing = $derived(value.items.some((item) => item.reason != null || item.failedPhase != null))}
        <table>
          <thead>
            <tr>
              <th scope="col">{t('backups.database')}</th>
              <th scope="col">{t('backups.result')}</th>
              {#if failing}<th scope="col">{t('run.failedPhase')}</th><th scope="col">{t('run.reason')}</th>{/if}
              <th scope="col" class="num">{t('backups.size')}</th>
              <th scope="col">{t('run.key')}</th>
            </tr>
          </thead>
          <tbody>
            {#each value.items as item, index (index)}
              <tr>
                <th scope="row" class="mono">{item.unit}</th>
                <td class="tx-{itemTone(item)} strong">{t(`backups.status.${item.status ?? 'success'}`)}</td>
                {#if failing}<td>{phase(item.failedPhase)}</td><td class="wrap">{@render reason(unitReason(item), `u${index}`)}</td>{/if}
                <td class="num">{item.plaintextSize != null ? formatBytes(item.plaintextSize, i18n.language) : ''}</td>
                <td class="mono">{item.keyId ?? ''}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    </section>

    {#if value.items.some((item) => item.copies.length > 0)}
      {const copyFailing = $derived(value.items.some((item) => item.copies.some((copy) => copy.reason != null)))}
      <section class="box wide" aria-label={t('run.copiesTitle')}>
        <h2>{t('run.copiesTitle')}</h2>
        <table>
          <thead>
            <tr>
              <th scope="col">{t('backups.database')}</th>
              <th scope="col">{t('run.target')}</th>
              <th scope="col">{t('run.state')}</th>
              <th scope="col" class="num">{t('backups.stored')}</th>
              <th scope="col" class="num">{t('run.attempts')}</th>
              {#if copyFailing}<th scope="col">{t('run.reason')}</th>{/if}
              <th scope="col">{t('run.locked')}</th>
              <th scope="col">{t('backups.kept')}</th>
            </tr>
          </thead>
          <tbody>
            {#each value.items as item, index (index)}
              {#each item.copies as copy (copy.targetId)}
                <tr>
                  <th scope="row" class="mono">{item.unit}</th>
                  <td><a href={hrefFor({ name: 'target', id: copy.targetId })}>{copy.targetName ?? copy.targetId}</a></td>
                  <td class="tx-{copyTone(copy)} strong">{t(`backups.copyState.${copy.state ?? 'failed'}`)}</td>
                  <td class="num">{copy.ciphertextSize > 0 ? formatBytes(copy.ciphertextSize, i18n.language) : ''}</td>
                  <td class="num">{copy.attempts > 0 ? i18n.number(copy.attempts) : ''}</td>
                  {#if copyFailing}<td class="wrap">{@render reason(copy.reason, `c${index}-${copy.targetId}`)}</td>{/if}
                  <td>{#if copy.lockedUntilUtc}<span class="mono">{formatUtc(copy.lockedUntilUtc)}</span>{:else}<span class="sub">{t('run.notLocked')}</span>{/if}</td>
                  <td>{#each retentionLines(copy.retention, t) as line, n (n)}<span class="block">{line}</span>{/each}</td>
                </tr>
              {/each}
            {/each}
          </tbody>
        </table>
      </section>
    {/if}
  {/if}
</div>
