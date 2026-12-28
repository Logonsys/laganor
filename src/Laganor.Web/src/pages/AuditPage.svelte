<script lang="ts">
  import { untrack } from 'svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import StateMessage from '../components/StateMessage.svelte';
  import { api, session } from '../lib/app.svelte';
  import { maxPageLimit, nextPage } from '../lib/api/client';
  import type { AuditRecord, AuditVerification, Page, User } from '../lib/api/types';
  import { auditAreas, auditQuery, detailText, emptyFilters, filterProblems, isFiltered, targetText, toCsv, type AuditFilters, type AuditOutcomeChoice } from '../lib/audit';
  import { useShell } from '../lib/context';
  import { outcomeTone } from '../lib/display';
  import { saveText } from '../lib/download';
  import { describeError } from '../lib/errors';
  import { formatUtc, utcDate } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { allows, canReadAudit } from '../lib/permissions';
  import { Resource } from '../lib/resource.svelte';
  import { hrefFor } from '../lib/router.svelte';

  const data = useShell();
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const role = $derived(session.role);
  const allowed = $derived(canReadAudit(role));
  const administrator = $derived(allows(role, 'administer'));

  const pageSize = 50;
  const exportLimit = 10000;
  const outcomes: readonly AuditOutcomeChoice[] = ['all', 'success', 'failure', 'denied'];

  const records = new Resource<Page<AuditRecord>>();
  const users = new Resource<User[]>();
  const userNames = $derived(new Map((users.data ?? []).map((user) => [user.id, user.userName])));
  let draft = $state<AuditFilters>({ ...emptyFilters });
  let applied = $state<AuditFilters>({ ...emptyFilters });
  let offset = $state(0);
  let open = $state<number | null>(null);
  let verification = $state<{ result: AuditVerification; at: Date } | null>(null);
  let verifying = $state(false);
  let verifyError = $state<string | null>(null);
  let exporting = $state(false);
  let exportNote = $state<string | null>(null);

  const problems = $derived(filterProblems(draft));
  const list = $derived(records.data);

  $effect(() => {
    const query = auditQuery(applied);
    const from = offset;
    if (!allowed) {
      return;
    }
    untrack(() => void records.load(async () => (await api.page<AuditRecord>('/audit', { offset: from, limit: pageSize }, query)).data));
  });

  $effect(() => {
    if (administrator) {
      untrack(() => void users.load(async () => (await api.page<User>('/users', { limit: maxPageLimit })).data.items));
    }
  });

  function apply(event: SubmitEvent): void {
    event.preventDefault();
    if (problems.length > 0) {
      return;
    }
    open = null;
    offset = 0;
    applied = { ...draft };
  }

  function clear(): void {
    draft = { ...emptyFilters };
    applied = { ...emptyFilters };
    offset = 0;
    open = null;
  }

  async function verify(): Promise<void> {
    verifying = true;
    verifyError = null;
    try {
      verification = { result: (await api.get<AuditVerification>('/audit/verification')).data, at: new Date() };
    } catch (error) {
      verifyError = describeError(error, t).title;
    } finally {
      verifying = false;
    }
  }

  async function exportCsv(): Promise<void> {
    exporting = true;
    exportNote = null;
    try {
      const query = auditQuery(applied);
      const all: AuditRecord[] = [];
      let request: { offset?: number; limit?: number } | null = { offset: 0, limit: maxPageLimit };
      let total = 0;
      while (request !== null && all.length < exportLimit) {
        const page: Page<AuditRecord> = (await api.page<AuditRecord>('/audit', request, query)).data;
        all.push(...page.items);
        total = page.total;
        request = nextPage(page);
      }
      const written = all.slice(0, exportLimit);
      saveText(`laganor-audit-${utcDate(new Date())}.csv`, toCsv(written), 'text/csv');
      exportNote = written.length < total ? t('auditLog.export.partial', { written: i18n.number(written.length), total: i18n.number(total) }) : i18n.plural('auditLog.export.done', written.length);
    } catch (error) {
      exportNote = describeError(error, t).title;
    } finally {
      exporting = false;
    }
  }
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: hrefFor({ name: 'host' }) }, { label: t('tree.administration') }, { label: t('tree.audit') }]}
  title={t('tree.audit')}
  stateText={verification === null ? undefined : verification.result.intact ? t('auditLog.state.intact') : t('auditLog.state.broken')}
  stateTone={verification !== null && !verification.result.intact ? 'bad' : 'calm'}
  description={list === null ? t('auditLog.description') : i18n.plural(isFiltered(applied) ? 'auditLog.countFiltered' : 'auditLog.count', list.total)}
  tabsLabel={t('auditLog.sections')}
  tabHref={hrefFor({ name: 'audit' })} />

{#if !allowed}
  <div class="content"><p class="msg">{t('auditLog.restricted')}</p></div>
{:else}
  <div class="content boxes">
    <form class="box wide" aria-label={t('auditLog.filter.title')} novalidate onsubmit={apply}>
      <h2>{t('auditLog.filter.title')}<span>{administrator ? t('auditLog.filter.all') : t('auditLog.filter.own')}</span></h2>
      <div class="audit-filter">
        <div class="stack">
          <label for="a-from">{t('auditLog.filter.from')}</label>
          <input id="a-from" type="text" class="mono" autocomplete="off" spellcheck="false" bind:value={draft.from} aria-invalid={problems.includes('from') || problems.includes('range')} aria-describedby="a-from-hint" />
          <span class="hint" id="a-from-hint">{t('auditLog.filter.fromHint')}</span>
        </div>
        <div class="stack">
          <label for="a-to">{t('auditLog.filter.to')}</label>
          <input id="a-to" type="text" class="mono" autocomplete="off" spellcheck="false" bind:value={draft.to} aria-invalid={problems.includes('to') || problems.includes('range')} aria-describedby="a-to-hint" />
          <span class="hint" id="a-to-hint">{t('auditLog.filter.toHint')}</span>
        </div>
        {#if administrator}
          <div class="stack">
            <label for="a-actor">{t('auditLog.filter.actor')}</label>
            <input id="a-actor" type="text" class="mono" autocomplete="off" autocapitalize="none" spellcheck="false" bind:value={draft.actor} />
          </div>
        {/if}
        <div class="stack">
          <label for="a-area">{t('auditLog.filter.area')}</label>
          <select id="a-area" bind:value={draft.area}>
            <option value="">{t('auditLog.area.all')}</option>
            {#each auditAreas as area (area)}<option value={area}>{t(`auditLog.area.${area.slice(0, -1)}`)}</option>{/each}
          </select>
        </div>
        <div class="stack">
          <label for="a-outcome">{t('auditLog.filter.outcome')}</label>
          <select id="a-outcome" bind:value={draft.outcome}>
            {#each outcomes as outcome (outcome)}<option value={outcome}>{outcome === 'all' ? t('auditLog.outcome.all') : t(`audit.outcome.${outcome}`)}</option>{/each}
          </select>
        </div>
        <div class="stack">
          <label for="a-target">{t('auditLog.filter.target')}</label>
          <input id="a-target" type="text" class="mono" autocomplete="off" autocapitalize="none" spellcheck="false" bind:value={draft.targetId} aria-describedby="a-target-hint" />
          <span class="hint" id="a-target-hint">{t('auditLog.filter.targetHint')}</span>
        </div>
      </div>
      {#if problems.length > 0}
        <p class="msg err" role="alert">{t(`auditLog.problem.${problems[0]}`)}</p>
      {/if}
      <div class="tb pad sep">
        <button type="submit" class="pri" disabled={problems.length > 0}>{t('auditLog.filter.apply')}</button>
        <button type="button" disabled={!isFiltered(applied) && !isFiltered(draft)} onclick={clear}>{t('auditLog.filter.clear')}</button>
        <button type="button" disabled={exporting || list === null || list.total === 0} onclick={() => void exportCsv()}>{t('auditLog.export.button')}</button>
        {#if exportNote !== null}<span class="hint inline" role="status">{exportNote}</span>{/if}
      </div>
    </form>

    <section class="box wide" aria-label={t('auditLog.records.title')}>
      <h2>{t('auditLog.records.title')}<span>{t('auditLog.records.aside')}</span></h2>
      {#if list === null}
        <StateMessage status={records.status} error={records.error} />
      {:else if list.total === 0}
        <p class="msg">{isFiltered(applied) ? t('auditLog.records.noneFiltered') : t('auditLog.records.none')}</p>
      {:else}
        <table class="audit">
          <thead>
            <tr>
              <th scope="col">{t('events.time')}</th>
              <th scope="col">{t('events.actor')}</th>
              <th scope="col">{t('events.from')}</th>
              <th scope="col">{t('events.action')}</th>
              <th scope="col">{t('events.target')}</th>
              <th scope="col">{t('events.outcome')}</th>
              <th scope="col" class="num">{t('auditLog.records.detail')}</th>
            </tr>
          </thead>
          <tbody>
            {#each list.items as record (record.sequence)}
              {const shown = $derived(open === record.sequence)}
              <tr>
                <td class="mono">{formatUtc(record.occurredUtc)}</td>
                <td class="mono">{record.actorName}</td>
                <td class="mono">{record.sourceAddress ?? ''}</td>
                <th scope="row" class="mono">{record.action}</th>
                <td class="mono wrap">{targetText(record, userNames)}</td>
                <td class="tx-{outcomeTone(record.outcome)}">{t(`audit.outcome.${record.outcome}`)}</td>
                <td class="num">
                  {#if record.detail != null}
                    <button type="button" class="linkish" aria-expanded={shown} aria-controls={`a-detail-${record.sequence}`} onclick={() => (open = shown ? null : record.sequence)}>
                      {shown ? t('auditLog.records.hide') : t('auditLog.records.show')}
                    </button>
                  {/if}
                </td>
              </tr>
              {#if shown}
                <tr class="editrow" id={`a-detail-${record.sequence}`}>
                  <td colspan="7">
                    <span class="sub">{t('auditLog.records.sequence', { sequence: i18n.number(record.sequence) })}</span>
                    <pre class="mono audit-detail">{detailText(record.detail)}</pre>
                  </td>
                </tr>
              {/if}
            {/each}
          </tbody>
        </table>
        <div class="pager">
          <span class="sub">{t('auditLog.records.range', { from: i18n.number(list.offset + 1), to: i18n.number(list.offset + list.items.length), total: i18n.number(list.total) })}</span>
          <div class="tb">
            <button type="button" disabled={list.offset === 0} onclick={() => ((open = null), (offset = Math.max(0, list.offset - pageSize)))}>{t('backups.previous')}</button>
            <button type="button" disabled={list.offset + list.items.length >= list.total} onclick={() => ((open = null), (offset = list.offset + pageSize))}>{t('backups.next')}</button>
          </div>
        </div>
      {/if}
    </section>

    <section class="box wide" aria-label={t('auditLog.integrity.title')}>
      <h2>{t('auditLog.integrity.title')}</h2>
      <p class="msg">{t('auditLog.integrity.text')}</p>
      <dl class="sep">
        <dt>{t('auditLog.integrity.result')}</dt>
        <dd>
          {#if !administrator}
            {t('auditLog.integrity.administratorOnly')}
          {:else if verification === null}
            {t('auditLog.integrity.notChecked')}
          {:else if verification.result.intact}
            {i18n.plural('auditLog.integrity.intact', verification.result.recordsVerified)}
          {:else}
            <span class="tx-bad">{t('auditLog.integrity.broken', { sequence: i18n.number(verification.result.brokenAtSequence ?? 0) })}</span>
          {/if}
        </dd>
        {#if verification !== null}
          <dt>{t('auditLog.integrity.checked')}</dt>
          <dd class="mono">{formatUtc(verification.at)}</dd>
        {/if}
      </dl>
      {#if verifyError !== null}<p class="msg err sep" role="alert">{verifyError}</p>{/if}
      {#if administrator}
        <div class="tb pad sep">
          <button type="button" disabled={verifying} onclick={() => void verify()}>{verification === null ? t('auditLog.integrity.verify') : t('auditLog.integrity.verifyAgain')}</button>
          {#if verifying}<span class="hint inline" role="status">{t('auditLog.integrity.verifying')}</span>{/if}
        </div>
      {/if}
    </section>
  </div>
{/if}
