<script lang="ts">
  import RichText from '../RichText.svelte';
  import { useShell } from '../../lib/context';
  import { formatBytes, formatUtc } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { laneDescription, laneKinds, lanes, parseUtcInput, timeProblem, type RestoreKit } from '../../lib/restore';
  import type { RestorePageState } from '../../lib/restorePage.svelte';

  interface Props {
    page: RestorePageState;
    locked: boolean;
  }

  let { page, locked }: Props = $props();

  const data = useShell();
  const kit: RestoreKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), number: (value) => i18n.number(value), get language() { return i18n.language; } };
  const options = $derived(page.options.data);
  const form = $derived(page.form);
  const database = $derived(page.database);
  const evaluation = $derived(page.current ? page.evaluation : null);
  const latest = $derived(evaluation?.latestUtc ?? database?.latestUtc ?? null);
  const earliest = $derived(evaluation?.earliestUtc ?? database?.earliestUtc ?? null);
  const pointInTime = $derived(database?.pointInTime ?? false);
  const problem = $derived(form.point === 'time' ? timeProblem(form.time, earliest, latest) : null);
  const serverIssue = $derived(evaluation?.fieldErrors.find((error) => error.field === 'point' || error.field === 'point.utc') ?? null);
  const engine = $derived(data.engines.data?.find((entry) => entry.id === options?.engine) ?? null);
  const kinds = $derived(laneKinds(engine?.backupMethods ?? null));
  const point = $derived.by(() => {
    if (evaluation?.plan != null) {
      return new Date(evaluation.plan.pointUtc);
    }
    if (form.point === 'time') {
      return parseUtcInput(form.time);
    }
    return latest === null ? null : new Date(latest);
  });
  const timeline = $derived(page.timeline.data);
  const drawn = $derived(timeline === null ? null : lanes(timeline, point));

  function sizeText(bytes: number | null | undefined): string {
    return bytes == null ? '' : ` (${formatBytes(bytes, i18n.language)})`;
  }
</script>

<section class="box wide" aria-label={t('restore.what.title')}>
  <h2>{t('restore.what.title')}</h2>
  <fieldset class="plain" disabled={locked}>
    <legend class="sr-only">{t('restore.what.title')}</legend>
    <div class="f">
      <label for="r-db">{t('restore.what.database')}</label>
      <div class="stack">
        <select id="r-db" class="narrow" value={form.database} onchange={(event) => page.selectDatabase(event.currentTarget.value)}>
          {#each options?.databases ?? [] as item (item.name)}<option value={item.name}>{item.name}{sizeText(item.sizeBytes)}</option>{/each}
        </select>
        {#if database !== null && !database.sizeLive}<span class="hint">{t('restore.what.sizeFromBackup')}</span>{/if}
      </div>

      <span id="r-when">{t('restore.what.restoreTo')}</span>
      <div class="stack">
        <div class="choices" role="radiogroup" aria-labelledby="r-when">
          <label class="opt"><input type="radio" name="r-when" value="latest" checked={form.point === 'latest'} onchange={() => page.update({ point: 'latest' })} />{#if latest !== null}<RichText template={t('restore.what.latestAt')} mono={{ time: formatUtc(latest) }} />{:else}{t('restore.what.latest')}{/if}</label>
          <label class="opt"><input type="radio" name="r-when" value="time" checked={form.point === 'time'} disabled={!pointInTime} aria-describedby="r-when-hint" onchange={() => page.update({ point: 'time' })} />{t('restore.what.pointInTime')}</label>
          {#if form.point === 'time'}
            <span class="row nowrap">
              <label class="sr-only" for="r-time">{t('restore.what.timeLabel')}</label>
              <input id="r-time" type="text" class="mono time" autocomplete="off" spellcheck="false" placeholder={t('restore.what.timePlaceholder')} value={form.time} aria-invalid={problem !== null || serverIssue !== null} aria-describedby="r-when-hint" oninput={(event) => page.update({ time: event.currentTarget.value })} />
              <span class="unit">UTC</span>
            </span>
          {/if}
          <label class="opt"><input type="radio" name="r-when" value="backup" checked={form.point === 'backup'} onchange={() => page.update({ point: 'backup' })} />{t('restore.what.backup')}</label>
          {#if form.point === 'backup'}
            <span>
              <label class="sr-only" for="r-backup">{t('restore.what.backupLabel')}</label>
              <select id="r-backup" value={form.backup} onchange={(event) => page.update({ backup: event.currentTarget.value })}>
                {#each database?.backups ?? [] as item (item.artifactId)}<option value={item.artifactId}>{t(`restore.kind.${item.kind}`)}, {formatUtc(item.pointUtc)}, {formatBytes(item.plaintextSize, i18n.language)}</option>{/each}
              </select>
            </span>
          {/if}
        </div>
        {#if form.point === 'time' && earliest !== null && latest !== null}
          <span class="hint" id="r-when-hint"><RichText template={t('restore.what.timeHint')} mono={{ earliest: formatUtc(earliest), latest: formatUtc(latest) }} /></span>
        {:else if !pointInTime && database?.pointInTimeReason != null}
          <span class="hint" id="r-when-hint">{t('restore.what.noPointInTime', { reason: database.pointInTimeReason.message })}</span>
        {:else if form.point === 'backup'}
          <span class="hint" id="r-when-hint">{t('restore.what.backupHint')}</span>
        {:else}
          <span class="hint" id="r-when-hint">{t('restore.what.latestHint')}</span>
        {/if}
      </div>
      {#if form.point === 'time' && problem !== null}
        <p class="error" role="alert"><RichText template={t(`restore.what.time.${problem}`)} mono={{ earliest: formatUtc(earliest), latest: formatUtc(latest) }} /></p>
      {:else if serverIssue !== null}
        <p class="error" role="alert">{serverIssue.message}</p>
      {/if}
    </div>
  </fieldset>
  <div class="chart restore-lanes">
    {#if timeline === null || drawn === null}
      <p class="msg">{page.timeline.status === 'error' ? t('restore.lane.unavailable') : t('restore.lane.loading')}</p>
    {:else}
      <div class="plot">
        {#each kinds as kind (kind)}
          <div class="lane k-{kind}">
            <span>{t(`restore.kind.${kind}`)}</span>
            <i role="img" aria-label="{t(`restore.kind.${kind}`)}: {laneDescription(kind, timeline, kit)}">
              {#each kind === 'full' ? drawn.full : kind === 'differential' ? drawn.differential : drawn.log as mark, index (index)}
                <b class={[`s-${mark.state}`, { span: mark.width > 0 }]} style:left="{mark.left}%" style:width={mark.width > 0 ? `${mark.width}%` : null} title={formatUtc(mark.at)}></b>
              {/each}
            </i>
          </div>
        {/each}
        <div class="lane k-selected">
          <span>{t('restore.lane.selected')}</span>
          <i role="img" aria-label={point === null ? t('restore.lane.noPoint') : t('restore.lane.selectedAria', { time: formatUtc(point) })}>
            {#if drawn.selected !== null}<b class="s-selected" style:left="{drawn.selected.left}%"></b>{/if}
          </i>
        </div>
        <div class="axis mono"><span></span><div>{#each drawn.axis as label, index (index)}<span>{label}</span>{/each}</div></div>
      </div>
      <p class="msg legend"><span class="sub">{t('restore.lane.legend')}</span></p>
    {/if}
  </div>
</section>
