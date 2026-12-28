<script lang="ts">
  import RichText from '../RichText.svelte';
  import { formatBytes, formatUtc, formatUtcTime } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { formatSeconds, planRows, type PlanRow, type RestoreKit } from '../../lib/restore';
  import type { RestorePageState } from '../../lib/restorePage.svelte';

  interface Props {
    page: RestorePageState;
    locked: boolean;
  }

  let { page, locked }: Props = $props();

  const kit: RestoreKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), number: (value) => i18n.number(value), get language() { return i18n.language; } };
  const evaluation = $derived(page.evaluation);
  const stale = $derived(!page.current || page.evaluating);
  const plan = $derived(evaluation?.plan ?? null);
  const rows = $derived(plan === null ? [] : planRows(plan.steps));
  const serverReads = $derived(evaluation?.checks.some((check) => check.code === 'download' && check.variant === 'server-reads') ?? false);
  const fallback = $derived(evaluation?.fallback ?? null);
  const options = $derived(evaluation?.readOptions ?? []);
  const complete = $derived(options.filter((option) => option.complete));
  const cheapest = $derived(options.find((option) => option.targetId === evaluation?.cheapestTargetId) ?? null);
  const readIssue = $derived(evaluation?.fieldErrors.find((error) => error.field === 'readFrom') ?? null);
  const others = $derived(complete.filter((option) => option.targetId !== cheapest?.targetId));

  function shortKey(key: string): string {
    return key.split('-').slice(0, 2).join('-');
  }

  function typeText(row: PlanRow): string {
    return row.kind === 'log' && row.count > 1 ? kit.plural('restore.plan.logs', row.count) : t(`restore.kind.${row.kind}`);
  }

  function takenText(row: PlanRow): string {
    if (row.takenTo === null) {
      return formatUtc(row.takenFrom);
    }
    const sameDay = row.takenFrom.slice(0, 10) === row.takenTo.slice(0, 10);
    return t('restore.plan.range', { from: formatUtc(row.takenFrom), to: sameDay ? `${formatUtcTime(row.takenTo)}Z` : formatUtc(row.takenTo) });
  }

  function integrityText(row: PlanRow): string {
    if (row.integrity.kind === 'drill') {
      return t('restore.plan.integrity.drill');
    }
    if (row.integrity.kind === 'restore') {
      return t('restore.plan.integrity.restore');
    }
    return row.kind === 'log' ? (row.count > 1 ? t('restore.plan.integrity.logs') : t('restore.plan.integrity.log')) : t('restore.plan.integrity.checksum');
  }

  function fallbackText(): { template: string; mono: Record<string, string>; plain: Record<string, string> } | null {
    if (fallback === null) {
      return null;
    }
    const parts: string[] = [t(`restore.fallback.${fallback.reason.code.replace('core.restore-', '')}`)];
    const extras: string[] = [];
    if (fallback.extraDifferentials > 0) {
      extras.push(kit.plural('restore.fallback.differentials', fallback.extraDifferentials));
    }
    if (fallback.extraLogs > 0) {
      extras.push(kit.plural('restore.fallback.logs', fallback.extraLogs));
    }
    if (extras.length > 0) {
      parts.push(t('restore.fallback.needs', { items: extras.join(t('restore.fallback.and')) }));
    }
    if (fallback.extraSeconds != null && fallback.extraSeconds > 0) {
      parts.push(t('restore.fallback.longer', { duration: formatSeconds(fallback.extraSeconds, kit) }));
    } else if (fallback.extraSeconds == null && fallback.extraBytes > 0) {
      parts.push(t('restore.fallback.longerUnknown', { size: formatBytes(fallback.extraBytes, i18n.language) }));
    }
    return { template: parts.join(' '), mono: { natural: formatUtc(fallback.naturalBaseUtc), used: formatUtc(fallback.usedBaseUtc) }, plain: {} };
  }

  const sentence = $derived(fallbackText());
</script>

<section class={['box wide', { recalc: stale }]} aria-label={t('restore.plan.title')} aria-busy={stale}>
  <h2>{t('restore.plan.title')}<span>{page.evaluating ? t('restore.recalculating') : t('restore.plan.aside')}</span></h2>
  {#if evaluation === null}
    <p class="msg">{page.evaluationError?.title ?? t('restore.plan.loading')}</p>
  {:else if plan === null}
    <p class="msg err calc" role="alert">{evaluation.problem?.message ?? evaluation.fieldErrors.find((error) => error.field === 'point' || error.field === 'point.utc' || error.field === 'database')?.message ?? t('restore.plan.none')}</p>
  {:else}
    <div class="calc scroll">
      <table class="plan">
        <thead>
          <tr>
            <th scope="col">{t('restore.plan.step')}</th>
            <th scope="col">{t('restore.plan.type')}</th>
            <th scope="col">{t('restore.plan.taken')}</th>
            <th scope="col" class="num">{t('restore.plan.size')}</th>
            <th scope="col" class="num">{t('restore.plan.download')}</th>
            <th scope="col">{t('restore.plan.storedIn')}</th>
            <th scope="col">{t('restore.plan.key')}</th>
            <th scope="col">{t('restore.plan.integrity')}</th>
          </tr>
        </thead>
        <tbody>
          {#each rows as row (row.first)}
            <tr>
              <td class="mono">{row.count > 1 ? t('restore.plan.stepRange', { from: i18n.number(row.first), to: i18n.number(row.last) }) : i18n.number(row.first)}</td>
              <th scope="row">{typeText(row)}</th>
              <td class="mono">{takenText(row)}</td>
              <td class="num">{row.size === null ? '' : formatBytes(row.size, i18n.language)}</td>
              <td class="num">{serverReads ? t('restore.plan.serverReads') : formatBytes(row.download, i18n.language)}</td>
              <td>{row.targetName}</td>
              <td>{#if row.encrypted && row.keys.length > 0}<span class="mono" title={row.keys.join(', ')}>{row.keys.map(shortKey).join(', ')}</span>{:else}<span class="sub">{t('restore.plan.notEncrypted')}</span>{/if}</td>
              <td>{serverReads ? t('restore.plan.integrity.serverReads') : integrityText(row)}{#if !serverReads && row.integrity.atUtc != null}<span class="sub block mono">{formatUtc(row.integrity.atUtc)}</span>{/if}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    </div>
    {#if sentence !== null}
      <p class="msg sep tx-warn calc" role="note"><RichText template={sentence.template} mono={sentence.mono} plain={sentence.plain} /></p>
    {/if}
    {#if options.length > 1 || readIssue !== null}
      <fieldset class="plain sep" disabled={locked}>
        <legend class="sr-only">{t('restore.plan.readFrom')}</legend>
        <div class="f">
          <label for="r-read">{t('restore.plan.readFrom')}</label>
          <div class="stack">
            <select id="r-read" class="narrow" value={page.form.readFrom} onchange={(event) => page.update({ readFrom: event.currentTarget.value })}>
              <option value="">{cheapest === null ? t('restore.plan.readAuto') : t('restore.plan.readAutoCheapest', { target: cheapest.targetName })}</option>
              {#each options as option (option.targetId)}
                <option value={option.targetId} disabled={!option.complete}>{option.complete ? t('restore.plan.readOption', { target: option.targetName, cost: t(`restore.cost.${option.readCost}`) }) : t('restore.plan.readIncomplete', { target: option.targetName })}</option>
              {/each}
            </select>
            {#if cheapest !== null && others.length > 0}
              <span class="hint">{t('restore.plan.cheaper', { target: cheapest.targetName, why: t(`restore.costWhy.${cheapest.readCost}`), others: others.map((other) => t('restore.plan.otherCost', { target: other.targetName, why: t(`restore.costWhy.${other.readCost}`) })).join('; ') })}</span>
            {:else if cheapest === null && complete.length === 0}
              <span class="hint">{t('restore.plan.mixed')}</span>
            {/if}
          </div>
          {#if readIssue !== null}<p class="error">{readIssue.message}</p>{/if}
        </div>
      </fieldset>
    {/if}
  {/if}
</section>
