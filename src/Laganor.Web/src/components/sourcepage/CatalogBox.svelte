<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import { done as doneOutcome, failed as failedOutcome, running as runningOutcome, type ActionOutcome } from '../../lib/actionResult';
  import { untrack } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import { buildPath, maxPageLimit, nextPage } from '../../lib/api/client';
  import type { Artifact, ArtifactContext, Operation, Page } from '../../lib/api/types';
  import { retentionLines, shortDuration } from '../../lib/backups';
  import {
    artifactCondition,
    catalogColumns,
    catalogCsv,
    catalogProblems,
    catalogQuery,
    columnsStorageKey,
    conditionTone,
    copyDestinations,
    durationSeconds,
    emptyCatalogFilters,
    fixedColumns,
    lockedUntil,
    readColumns,
    storedBytes,
    type CatalogColumn,
    type CatalogFilters,
    type CatalogKind
  } from '../../lib/catalog';
  import { useShell } from '../../lib/context';
  import { saveText } from '../../lib/download';
  import { describeError } from '../../lib/errors';
  import { formatBytes, formatUtc, utcDate } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { waitForOperation } from '../../lib/operations';
  import { Resource } from '../../lib/resource.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    sourceId: string;
    units: readonly string[];
    canOperate: boolean;
    canAdminister: boolean;
  }

  let { sourceId, units, canOperate, canAdminister }: Props = $props();

  const data = useShell();
  const pageSize = 25;
  const exportLimit = 10000;
  const list = new Resource<Page<Artifact>>();
  const detail = new Resource<Artifact>();
  const context = new Resource<ArtifactContext>();
  let draft = $state<CatalogFilters>({ ...emptyCatalogFilters });
  let applied = $state<CatalogFilters>({ ...emptyCatalogFilters });
  let offset = $state(0);
  let selected = $state<string | null>(null);
  let columns = $state<CatalogColumn[]>(readColumns(typeof localStorage === 'undefined' ? null : localStorage.getItem(columnsStorageKey)));
  let choosing = $state(false);
  let confirming = $state(false);
  let copying = $state(false);
  let destination = $state('');
  let running = $state<'verify' | 'download' | 'copy' | null>(null);
  let busy = $state(false);
  let outcomeOf = $state<(() => ActionOutcome) | null>(null);
  const outcome = $derived(outcomeOf === null ? null : outcomeOf());
  let fresh = $state<string | null>(null);
  let exportNote = $state<string | null>(null);
  let reload = $state(0);

  const problems = $derived(catalogProblems(draft));
  const page = $derived(list.data);
  const artifact = $derived(detail.data);
  const links = $derived(artifact !== null && context.data?.artifactId === artifact.id ? context.data : null);
  const dependents = $derived(links === null || links.dependents.length === 0 ? null : links.dependents.map((entry) => `${i18n.number(entry.count)} ${t(`backups.kindName.${entry.backupKind}`)}`).join(', '));
  const destinations = $derived(artifact === null ? [] : copyDestinations(artifact.copies, data.targets.data ?? []));
  const targetNames = $derived(new Map((data.targets.data ?? []).map((target) => [target.id, target.name])));
  const days = (count: number): string => t('duration.days', { count });
  const kindOptions = $derived<{ value: CatalogKind; label: string }[]>([
    { value: '', label: t('catalog.kind.all') },
    { value: 'full', label: t('backups.kindName.full') },
    { value: 'differential', label: t('backups.kindName.differential') },
    { value: 'log', label: t('backups.kindName.log') }
  ]);
  const has = (column: CatalogColumn): boolean => columns.includes(column);

  $effect(() => {
    const query = catalogQuery(sourceId, applied, new Date());
    const from = offset;
    void reload;
    untrack(() => void list.load(async () => (await api.page<Artifact>('/catalog/artifacts', { offset: from, limit: pageSize }, query)).data));
  });

  $effect(() => {
    const id = selected;
    void reload;
    if (id === null) {
      untrack(() => {
        detail.reset();
        context.reset();
      });
      return;
    }
    untrack(() => {
      void detail.load(async () => (await api.get<Artifact>(`/catalog/artifacts/${encodeURIComponent(id)}`)).data);
      void context.load(async () => (await api.get<ArtifactContext>(`/catalog/artifacts/${encodeURIComponent(id)}/context`)).data);
    });
  });

  function apply(event: SubmitEvent): void {
    event.preventDefault();
    if (problems.length > 0) {
      return;
    }
    offset = 0;
    applied = { ...draft };
  }

  function toggle(column: CatalogColumn): void {
    columns = catalogColumns.filter((name) => (name === column ? !columns.includes(name) : columns.includes(name)));
    localStorage.setItem(columnsStorageKey, columns.join(','));
  }

  function choose(id: string): void {
    selected = selected === id ? null : id;
    confirming = false;
    copying = false;
    outcomeOf = null;
    fresh = null;
  }

  async function exportCsv(): Promise<void> {
    exportNote = null;
    try {
      const query = catalogQuery(sourceId, applied, new Date());
      const all: Artifact[] = [];
      let request: { offset?: number; limit?: number } | null = { offset: 0, limit: maxPageLimit };
      let total = 0;
      while (request !== null && all.length < exportLimit) {
        const part: Page<Artifact> = (await api.page<Artifact>('/catalog/artifacts', request, query)).data;
        all.push(...part.items);
        total = part.total;
        request = nextPage(part);
      }
      const written = all.slice(0, exportLimit);
      saveText(`laganor-backups-${sourceId}-${utcDate(new Date())}.csv`, catalogCsv(written), 'text/csv');
      exportNote = written.length < total ? t('catalog.export.partial', { written: i18n.number(written.length), total: i18n.number(total) }) : i18n.plural('catalog.export.done', written.length);
    } catch (error) {
      exportNote = describeError(error, t).title;
    }
  }

  async function verify(): Promise<void> {
    if (artifact === null) {
      return;
    }
    busy = true;
    running = 'verify';
    fresh = null;
    const stored = artifact.copies.filter((copy) => copy.state === 'committed');
    const names = stored.map((copy) => targetNames.get(copy.targetId) ?? copy.targetId).join(', ');
    outcomeOf = () => runningOutcome(t('catalog.result.verifying'), t('catalog.result.verifyingText', { targets: names }));
    try {
      const failed: string[] = [];
      for (const copy of stored) {
        const started = (await api.post<Operation>(`/catalog/artifacts/${encodeURIComponent(artifact.id)}/copies/${encodeURIComponent(copy.targetId)}/verify`, {})).data;
        void data.loadOperations();
        const finished = await waitForOperation(started.id);
        void data.loadOperations();
        if (finished.state !== 'succeeded') {
          failed.push(targetNames.get(copy.targetId) ?? copy.targetId);
        }
      }
      if (failed.length === 0) {
        const count = stored.length;
        const result = doneOutcome('', '');
        outcomeOf = () => ({ ...result, title: t('catalog.result.verified'), text: i18n.plural('catalog.verify.passed', count) });
      } else {
        const result = failedOutcome('', '');
        const targets = failed.join(', ');
        outcomeOf = () => ({ ...result, title: t('catalog.result.verifyFailed'), text: t('catalog.verify.failed', { targets }) });
      }
      reload++;
    } catch (error) {
      const result = failedOutcome('', '');
      outcomeOf = () => ({ ...result, title: t('catalog.result.verifyFailed'), text: describeError(error, t).title });
    } finally {
      busy = false;
      running = null;
    }
  }

  function openCopy(): void {
    destination = destinations[0]?.id ?? '';
    copying = true;
    outcomeOf = null;
  }

  async function copy(): Promise<void> {
    if (artifact === null || destination === '') {
      return;
    }
    busy = true;
    running = 'copy';
    fresh = null;
    const to = destination;
    const name = targetNames.get(to) ?? to;
    outcomeOf = () => runningOutcome(t('catalog.result.copying'), t('catalog.result.copyingText', { target: name }));
    try {
      const started = (await api.post<Operation>(`/catalog/artifacts/${encodeURIComponent(artifact.id)}/copies/${encodeURIComponent(to)}`, {})).data;
      void data.loadOperations();
      const finished = await waitForOperation(started.id);
      void data.loadOperations();
      if (finished.state === 'succeeded') {
        const result = doneOutcome('', '');
        outcomeOf = () => ({ ...result, title: t('catalog.result.copied'), text: t('catalog.copy.done', { target: name }) });
        fresh = to;
      } else {
        const result = failedOutcome('', '', null, finished.errorCode ?? null);
        outcomeOf = () => ({ ...result, title: t('catalog.result.copyFailed'), text: t('catalog.copy.failed', { target: name }) });
      }
      copying = false;
      reload++;
    } catch (error) {
      const result = failedOutcome('', '');
      outcomeOf = () => ({ ...result, title: t('catalog.result.copyFailed'), text: describeError(error, t).title });
      reload++;
    } finally {
      busy = false;
      running = null;
    }
  }

  async function download(): Promise<void> {
    if (artifact === null) {
      return;
    }
    busy = true;
    running = 'download';
    fresh = null;
    outcomeOf = () => runningOutcome(t('catalog.result.preparing'), t('catalog.result.preparingText'));
    try {
      const started = (await api.post<Operation>(`/catalog/artifacts/${encodeURIComponent(artifact.id)}/download`, {})).data;
      void data.loadOperations();
      const finished = await waitForOperation(started.id);
      void data.loadOperations();
      const result = finished.result as { downloadId?: string; fileName?: string } | null | undefined;
      if (finished.state !== 'succeeded' || result?.downloadId == null) {
        const failure = failedOutcome('', '', null, finished.errorCode ?? null);
        outcomeOf = () => ({ ...failure, title: t('catalog.result.downloadFailed'), text: t('catalog.download.failed') });
        return;
      }
      const name = result.fileName ?? '';
      const begun = doneOutcome('', '');
      outcomeOf = () => ({ ...begun, title: t('catalog.result.downloading'), text: t('catalog.download.started', { name }) });
      window.location.assign(buildPath(`/catalog/downloads/${encodeURIComponent(result.downloadId)}`));
    } catch (error) {
      const failure = failedOutcome('', '');
      outcomeOf = () => ({ ...failure, title: t('catalog.result.downloadFailed'), text: describeError(error, t).title });
    } finally {
      busy = false;
      running = null;
    }
  }

  async function setHold(hold: boolean): Promise<void> {
    if (artifact === null) {
      return;
    }
    busy = true;
    fresh = null;
    outcomeOf = null;
    try {
      const path = `/catalog/artifacts/${encodeURIComponent(artifact.id)}/hold`;
      if (hold) {
        await api.put(path, {});
      } else {
        await api.delete(path);
      }
      const result = doneOutcome('', '');
      outcomeOf = () => ({ ...result, title: hold ? t('catalog.result.held') : t('catalog.result.released'), text: hold ? t('catalog.hold.set') : t('catalog.hold.released') });
      reload++;
    } catch (error) {
      const result = failedOutcome('', '');
      outcomeOf = () => ({ ...result, title: t('catalog.result.holdFailed'), text: describeError(error, t).title });
      reload++;
    } finally {
      busy = false;
    }
  }

  async function remove(): Promise<void> {
    if (artifact === null) {
      return;
    }
    busy = true;
    fresh = null;
    outcomeOf = null;
    try {
      await api.delete(`/catalog/artifacts/${encodeURIComponent(artifact.id)}`);
      const unit = artifact.unit;
      const time = formatUtc(artifact.startedUtc);
      const result = doneOutcome('', '');
      outcomeOf = () => ({ ...result, title: t('catalog.result.deleted'), text: t('catalog.delete.done', { unit, time }) });
      confirming = false;
      reload++;
    } catch (error) {
      const result = failedOutcome('', '');
      outcomeOf = () => ({ ...result, title: t('catalog.result.deleteFailed'), text: describeError(error, t).title });
      confirming = false;
    } finally {
      busy = false;
    }
  }
</script>

<section class="box wide" aria-label={t('catalog.title')}>
  <h2>{t('catalog.title')}{#if page !== null}<span>{t('catalog.aside', { total: i18n.number(page.total) })}</span>{/if}</h2>
  <form class="catalog-filter" novalidate onsubmit={apply}>
    <div class="stack">
      <label for="c-unit">{t('backups.database')}</label>
      <select id="c-unit" bind:value={draft.unit}>
        <option value="">{t('catalog.unit.all', { count: i18n.number(units.length) })}</option>
        {#each units as unit (unit)}<option value={unit}>{unit}</option>{/each}
      </select>
    </div>
    <div class="stack">
      <label for="c-kind">{t('backups.kind')}</label>
      <select id="c-kind" bind:value={draft.kind}>
        {#each kindOptions as option (option.value)}<option value={option.value}>{option.label}</option>{/each}
      </select>
    </div>
    <div class="stack">
      <label for="c-taken">{t('backups.taken')}</label>
      <select id="c-taken" bind:value={draft.taken}>
        <option value="7">{t('catalog.taken.days', { count: 7 })}</option>
        <option value="30">{t('catalog.taken.days', { count: 30 })}</option>
        <option value="365">{t('catalog.taken.year')}</option>
        <option value="all">{t('catalog.taken.all')}</option>
        <option value="between">{t('catalog.taken.between')}</option>
      </select>
    </div>
    {#if draft.taken === 'between'}
      <div class="stack">
        <label for="c-from">{t('auditLog.filter.from')}</label>
        <input id="c-from" type="text" class="mono" autocomplete="off" spellcheck="false" bind:value={draft.from} aria-invalid={problems.includes('from') || problems.includes('range')} aria-describedby="c-from-hint" />
        <span class="hint" id="c-from-hint">{t('auditLog.filter.fromHint')}</span>
      </div>
      <div class="stack">
        <label for="c-to">{t('auditLog.filter.to')}</label>
        <input id="c-to" type="text" class="mono" autocomplete="off" spellcheck="false" bind:value={draft.to} aria-invalid={problems.includes('to') || problems.includes('range')} aria-describedby="c-to-hint" />
        <span class="hint" id="c-to-hint">{t('auditLog.filter.toHint')}</span>
      </div>
    {/if}
    <div class="stack">
      <label for="c-target">{t('catalog.filter.target')}</label>
      <select id="c-target" bind:value={draft.target}>
        <option value="">{t('catalog.target.any')}</option>
        {#each data.targets.data ?? [] as target (target.id)}<option value={target.id}>{target.name}</option>{/each}
      </select>
    </div>
    <div class="stack">
      <label for="c-state">{t('catalog.filter.state')}</label>
      <select id="c-state" bind:value={draft.state}>
        <option value="">{t('catalog.state.any')}</option>
        <option value="committed">{t('catalog.state.committed')}</option>
        <option value="failed">{t('catalog.state.failed')}</option>
        <option value="missing">{t('catalog.state.missing')}</option>
      </select>
    </div>
    <div class="stack end">
      <button type="submit" class="pri" disabled={problems.length > 0}>{t('catalog.filter.apply')}</button>
    </div>
  </form>
  {#if problems.length > 0}<p class="msg err" role="alert">{t(`auditLog.problem.${problems[0]}`)}</p>{/if}

  {#if page === null}
    <StateMessage status={list.status} error={list.error} />
  {:else if page.total === 0}
    <p class="msg sep">{t('catalog.none')}</p>
  {:else}
    <table class="fit catalog sep">
      <thead>
        <tr>
          <th scope="col">{t('backups.taken')}</th>
          <th scope="col">{t('backups.database')}</th>
          {#if has('kind')}<th scope="col">{t('backups.kind')}</th>{/if}
          {#if has('size')}<th scope="col" class="n">{t('backups.size')}</th>{/if}
          {#if has('stored')}<th scope="col" class="n">{t('backups.stored')}</th>{/if}
          {#if has('duration')}<th scope="col" class="n">{t('backups.duration')}</th>{/if}
          {#if has('copies')}<th scope="col">{t('backups.copies')}</th>{/if}
          {#if has('state')}<th scope="col">{t('catalog.filter.state')}</th>{/if}
          {#if has('key')}<th scope="col">{t('catalog.column.key')}</th>{/if}
          {#if has('locked')}<th scope="col">{t('catalog.column.locked')}</th>{/if}
        </tr>
      </thead>
      <tbody>
        {#each page.items as row (row.id)}
          {const condition = $derived(artifactCondition(row.copies))}
          {const size = $derived(storedBytes(row.copies))}
          {const seconds = $derived(durationSeconds(row))}
          {const lock = $derived(lockedUntil(row.copies, new Date()))}
          <tr class={{ selected: selected === row.id }}>
            <td class="mono"><button type="button" class="linkish mono" aria-pressed={selected === row.id} onclick={() => choose(row.id)}>{formatUtc(row.startedUtc)}</button></td>
            <th scope="row" class="mono">{row.unit}</th>
            {#if has('kind')}<td>{t(`backups.kindName.${row.backupKind}`)}</td>{/if}
            {#if has('size')}<td class="n">{formatBytes(row.plaintextSize, i18n.language)}</td>{/if}
            {#if has('stored')}<td class="n">{size === null ? t('backups.nothingStored') : formatBytes(size, i18n.language)}</td>{/if}
            {#if has('duration')}<td class="n">{seconds === null ? '' : shortDuration(seconds * 1000, t, days)}</td>{/if}
            {#if has('copies')}<td class="fold">{row.copies.filter((copy) => copy.state === 'committed').map((copy) => targetNames.get(copy.targetId) ?? copy.targetId).join(', ') || t('catalog.copies.none')}</td>{/if}
            {#if has('state')}<td class="tx-{conditionTone(condition)}">{t(`catalog.condition.${condition}`)}</td>{/if}
            {#if has('key')}<td class="mono">{row.keyId == null ? t('catalog.key.none') : row.keyId.slice(0, 9)}</td>{/if}
            {#if has('locked')}<td class="mono">{lock === null ? '' : formatUtc(lock)}</td>{/if}
          </tr>
        {/each}
      </tbody>
    </table>
    <div class="pager">
      <span class="sub">{t('catalog.range', { from: i18n.number(page.offset + 1), to: i18n.number(page.offset + page.items.length), total: i18n.number(page.total) })}</span>
      {#if exportNote !== null}<span class="hint inline" role="status">{exportNote}</span>{/if}
      <div class="tb">
        <button type="button" onclick={() => void exportCsv()}>{t('auditLog.export.button')}</button>
        <button type="button" aria-expanded={choosing} onclick={() => (choosing = !choosing)}>{t('catalog.columns')}</button>
        <button type="button" disabled={page.offset === 0} onclick={() => (offset = Math.max(0, page.offset - pageSize))}>{t('backups.previous')}</button>
        <button type="button" disabled={page.offset + page.items.length >= page.total} onclick={() => (offset = page.offset + pageSize)}>{t('backups.next')}</button>
      </div>
    </div>
    {#if choosing}
      <fieldset class="catalog-columns sep">
        <legend>{t('catalog.columnsLegend')}</legend>
        {#each catalogColumns.filter((column) => !fixedColumns.includes(column)) as column (column)}
          <label class="opt"><input type="checkbox" role="switch" class="sw" checked={has(column)} onchange={() => toggle(column)} /><span>{t(`catalog.columnName.${column}`)}</span></label>
        {/each}
      </fieldset>
    {/if}
  {/if}
</section>

{#if selected !== null}
  <section class="box wide" aria-label={t('catalog.selected.title')}>
    <h2>{t('catalog.selected.title')}{#if artifact !== null}<span>{artifact.unit}, {t(`backups.kindName.${artifact.backupKind}`)}, {formatUtc(artifact.startedUtc)}</span>{/if}</h2>
    {#if artifact === null}
      {#if outcome !== null && outcome.state !== 'running'}<ActionResult {outcome} />{:else}<StateMessage status={detail.status} error={detail.error} />{/if}
    {:else}
      {const condition = $derived(artifactCondition(artifact.copies))}
      {const stored = $derived(artifact.copies.filter((copy) => copy.state === 'committed'))}
      {const lock = $derived(lockedUntil(artifact.copies, new Date()))}
      <dl>
        <dt>{t('catalog.selected.id')}</dt>
        <dd class="mono">{artifact.id}</dd>
        <dt>{t('catalog.selected.takenBy')}</dt>
        <dd>
          {#if context.data === null}
            {t('ov.notKnown')}
          {:else if context.data.runId == null}
            {t('catalog.selected.noRun')}
          {:else}
            {#if context.data.jobName}{t('catalog.selected.job', { name: context.data.jobName })}, {/if}<a href={hrefFor({ name: 'source', id: sourceId, tab: 'backups', runId: context.data.runId })}>{t('run.title', { id: context.data.runId })}</a>, {context.data.startedBy ? t('backups.startedBy', { name: context.data.startedBy }) : t('backups.bySchedule')}
          {/if}
        </dd>
        <dt>{t('catalog.selected.times')}</dt>
        <dd class="mono">{formatUtc(artifact.startedUtc)}, {formatUtc(artifact.finishedUtc)}</dd>
        <dt>{t('backups.size')}</dt>
        <dd>{artifact.compression == null ? formatBytes(artifact.plaintextSize, i18n.language) : artifact.decodedSize == null ? t('catalog.selected.compressed', { size: formatBytes(artifact.plaintextSize, i18n.language) }) : t('catalog.selected.compressedFrom', { size: formatBytes(artifact.plaintextSize, i18n.language), decoded: formatBytes(artifact.decodedSize, i18n.language) })}</dd>
        <dt>{t('catalog.filter.state')}</dt>
        <dd class="tx-{conditionTone(condition)}">{t(`catalog.condition.${condition}`)}</dd>
        <dt>{t('catalog.selected.encryption')}</dt>
        <dd>{#if artifact.encrypted && artifact.keyId != null}{t('catalog.selected.encrypted')} <a class="mono" href={hrefFor({ name: 'key', id: artifact.keyId })}>{artifact.keyId}</a>{:else}<span class="tx-warn">{t('catalog.selected.notEncrypted')}</span>{/if}</dd>
        <dt>{t('catalog.selected.checksum')}</dt>
        <dd class="mono">{artifact.plaintextSha256 == null ? t('ov.notKnown') : `sha256 ${artifact.plaintextSha256.toLowerCase()}`}</dd>
        <dt>{t('catalog.selected.version')}</dt>
        <dd class="mono">{artifact.productVersion}</dd>
        {#if artifact.engineMetadata != null}
          <dt>{t('catalog.selected.engine')}</dt>
          <dd><pre class="mono audit-detail">{JSON.stringify(artifact.engineMetadata, null, 2)}</pre></dd>
        {/if}
        <dt>{t('catalog.selected.chain')}</dt>
        <dd>
          {#if context.data === null}
            {t('ov.notKnown')}
          {:else}
            <span class="block">{context.data.parentArtifactId == null ? t('catalog.chain.root') : context.data.parentStartedUtc == null ? t('catalog.chain.parentGone') : t('catalog.chain.parent', { kind: t(`backups.kindName.${context.data.parentBackupKind ?? 'full'}`), time: formatUtc(context.data.parentStartedUtc) })}</span>
            <span class="block">{dependents === null ? t('catalog.chain.noDependents') : t('catalog.chain.dependents', { list: dependents ?? '' })}</span>
          {/if}
        </dd>
        <dt>{t('catalog.selected.kept')}</dt>
        <dd>
          {#if context.data === null}
            {t('ov.notKnown')}
          {:else if context.data.retention.length === 0}
            {t('catalog.kept.nothing')}
          {:else}
            {#each context.data.retention as entry (entry.targetId)}
              <span class="block">{entry.targetName ?? entry.targetId}: {retentionLines(entry.retention, t).join(', ') || t('catalog.kept.noRule')}</span>
            {/each}
          {/if}
        </dd>
        <dt>{t('catalog.hold.label')}</dt>
        <dd>
          {#if canAdminister}
            <label class="opt hold"><input type="checkbox" role="switch" class="sw" checked={artifact.heldUtc != null} disabled={busy} aria-describedby="c-hold-hint" onchange={(event) => void setHold(event.currentTarget.checked)} /><span>{t('catalog.hold.switch')}</span></label>
          {:else}
            {artifact.heldUtc != null ? t('catalog.hold.on') : t('catalog.hold.off')}
          {/if}
          <span class="hint block" id="c-hold-hint">{artifact.heldUtc != null ? t('catalog.hold.since', { time: formatUtc(artifact.heldUtc), who: artifact.heldBy ?? '' }) : t('catalog.hold.hint')}</span>
        </dd>
        <dt>{t('catalog.selected.without')}</dt>
        <dd>{t('catalog.selected.withoutText')} {#if canAdminister}<a href={hrefFor({ name: 'keys' })}>{t('catalog.selected.how')}</a>{/if}</dd>
      </dl>
      <table class="fit sep">
        <caption class="sr-only">{t('catalog.copies.title')}</caption>
        <thead>
          <tr>
            <th scope="col">{t('catalog.filter.target')}</th>
            <th scope="col">{t('catalog.filter.state')}</th>
            <th scope="col" class="n">{t('backups.stored')}</th>
            <th scope="col">{t('catalog.copies.locked')}</th>
            <th scope="col">{t('catalog.copies.changed')}</th>
            <th scope="col">{t('catalog.copies.verified')}</th>
          </tr>
        </thead>
        <tbody>
          {#each artifact.copies as copy (copy.targetId)}
            <tr>
              <th scope="row"><a href={hrefFor({ name: 'target', id: copy.targetId })}>{targetNames.get(copy.targetId) ?? copy.targetId}</a>{#if fresh === copy.targetId}<span class="tag">{t('catalog.copies.new')}</span>{/if}</th>
              <td class={{ 'tx-bad': copy.state === 'failed' || copy.state === 'missing' }}>{t(`catalog.copies.state.${copy.state}`)}{#if copy.errorCode}<span class="code mono"> {copy.errorCode}</span>{/if}</td>
              <td class="n">{formatBytes(copy.ciphertextSize, i18n.language)}</td>
              <td class={{ mono: copy.retainUntilUtc != null }}>{copy.retainUntilUtc == null ? t('catalog.copies.noLock') : formatUtc(copy.retainUntilUtc)}</td>
              <td class="mono">{formatUtc(copy.stateChangedUtc)}</td>
              <td class={{ mono: copy.verifiedUtc != null }}>{copy.verifiedUtc == null ? t('catalog.copies.notVerified') : formatUtc(copy.verifiedUtc)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
      {#if copying}
        <form class="confirm-bar inbox" aria-labelledby="c-copy-title" onsubmit={(event) => { event.preventDefault(); void copy(); }}>
          <div class="stack">
            <label id="c-copy-title" for="c-copy-target">{t('catalog.copy.to')}</label>
            {#if destinations.length > 0}
              <select id="c-copy-target" bind:value={destination} disabled={busy} aria-describedby="c-copy-hint">
                {#each destinations as target (target.id)}<option value={target.id}>{target.name}</option>{/each}
              </select>
              <p class="hint" id="c-copy-hint">{t('catalog.copy.hint')}</p>
            {:else}
              <p class="hint" id="c-copy-target">{t('catalog.copy.none')}</p>
            {/if}
          </div>
          <div class="tb">
            {#if destinations.length > 0}<button type="submit" class="pri" disabled={busy}>{running === 'copy' ? t('catalog.copy.running') : t('catalog.copy.start')}</button>{/if}
            <button type="button" disabled={busy} onclick={() => (copying = false)}>{destinations.length > 0 ? t('catalog.copy.cancel') : t('catalog.copy.close')}</button>
          </div>
        </form>
      {:else if confirming}
        <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="c-delete-title">
          <div>
            <strong id="c-delete-title">{t('catalog.delete.question', { unit: artifact.unit, time: formatUtc(artifact.startedUtc) })}</strong>
            {#if links === null}<span class="block">{t('catalog.delete.dependentsUnknown')}</span>{:else if dependents !== null}<span class="block"><strong>{t('catalog.delete.dependents', { list: dependents })}</strong></span>{/if}
            <span>{t('catalog.delete.warning')}</span>
          </div>
          <div class="tb">
            <button type="button" class="pri" disabled={busy} onclick={() => void remove()}>{t('catalog.delete.confirm')}</button>
            <button type="button" disabled={busy} onclick={() => (confirming = false)}>{t('catalog.delete.keep')}</button>
          </div>
        </div>
      {:else}
        <div class="tb pad sep">
          {#if canOperate && artifact.unitKind === 'database' && stored.length > 0}<a class="button-link" href={hrefFor({ name: 'restore', id: sourceId, database: artifact.unit, backup: artifact.id })}>{t('catalog.action.restore')}</a>{/if}
          {#if canOperate}<button type="button" disabled={busy || stored.length === 0} onclick={() => void verify()}>{running === 'verify' ? t('catalog.verify.running') : t('catalog.action.verify')}</button>{/if}
          {#if canOperate}<button type="button" disabled={busy || stored.length === 0} onclick={openCopy}>{t('catalog.action.copy')}</button>{/if}
          {#if canAdminister}<button type="button" disabled={busy || stored.length === 0} aria-describedby="c-download-hint" onclick={() => void download()}>{running === 'download' ? t('catalog.download.preparing') : t('catalog.action.download')}</button>{/if}
          {#if canAdminister}<button type="button" disabled={busy || stored.length === 0 || lock !== null || artifact.heldUtc != null} onclick={() => (confirming = true)}>{t('catalog.action.delete')}</button>{/if}
          {#if canAdminister && artifact.heldUtc != null}<span class="hint inline">{t('catalog.delete.held')}</span>{:else if canAdminister && lock !== null}<span class="hint inline">{t('catalog.delete.locked', { time: formatUtc(lock) })}</span>{/if}
        </div>
        <ActionResult {outcome} />
        {#if canAdminister}<p class="hint padded" id="c-download-hint">{t('catalog.download.hint')}</p>{/if}
      {/if}
      {#if copying || confirming}<ActionResult {outcome} />{/if}
    {/if}
  </section>
{/if}
