<script lang="ts">
  import MonoText from '../../MonoText.svelte';
  import StateMessage from '../../StateMessage.svelte';
  import { i18n, t } from '../../../lib/i18n.svelte';
  import { formSchedule, laneDescription, laneSegments, rangeSegments, scheduleText, weekAxis, weekSentences, windowText, type TextKit } from '../../../lib/jobs';
  import type { JobsPageState } from '../../../lib/jobsPage.svelte';

  interface Props {
    jobs: JobsPageState;
  }

  let { jobs }: Props = $props();

  const kit: TextKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), get language() { return i18n.language; } };
  const plan = $derived(jobs.plan);
  const week = $derived(plan?.week ?? null);
  const axis = $derived(weekAxis(kit));
  const windowForm = $derived(jobs.windowForm);
  const sentences = $derived(week === null ? [] : weekSentences(week, windowForm !== null, jobs.zone, kit));
</script>

<section class={['box wide', { recalc: jobs.planning }]} aria-label={t('jobs.week.title')} aria-busy={jobs.planning}>
  <h2>{t('jobs.week.title')}<span>{jobs.planning ? t('jobs.recalculating') : t('jobs.week.aside')}</span></h2>
  {#if week === null}
    {#if jobs.planError !== null}
      <p class="msg err" role="alert">{jobs.planError.title}</p>
    {:else}
      <StateMessage status="loading" error={null} />
    {/if}
  {:else}
    <div class="chart calc">
      <div class="plot week">
        {#each week.lanes as lane, index (index)}
          {const draft = $derived(jobs.drafts[index])}
          {const runs = $derived(draft === undefined ? '' : scheduleText(formSchedule(draft.form), kit))}
          <div class="lane k-{lane.kind}">
            <span title={lane.jobName}>{lane.jobName}</span>
            <i role="img" aria-label="{lane.jobName}: {laneDescription(lane, runs, kit)}">
              {#each laneSegments(lane, week.fromUtc, week.toUtc) as segment, piece (piece)}<b style:left="{segment.left}%" style:width="{segment.width}%"></b>{/each}
            </i>
          </div>
        {/each}
        {#if windowForm !== null}
          <div class="lane k-window">
            <span>{t('jobs.week.window')}</span>
            <i role="img" aria-label={t('jobs.week.windowAria', { text: windowText(windowForm, kit) })}>
              {#each rangeSegments(week.window, week.fromUtc, week.toUtc) as segment, piece (piece)}<b style:left="{segment.left}%" style:width="{segment.width}%"></b>{/each}
            </i>
          </div>
        {/if}
        {#if week.otherSources.length > 0}
          <div class="lane k-other">
            <span>{t('jobs.week.others')}</span>
            <i
              role="img"
              aria-label={week.sharedStaging
                .map((use) => (use.typicalEnd == null ? t('jobs.week.otherAriaUnknown', { source: use.sourceName, job: use.jobName, start: use.typicalStart }) : t('jobs.week.otherAria', { source: use.sourceName, job: use.jobName, start: use.typicalStart, end: use.typicalEnd })))
                .join('; ')}>
              {#each week.otherSources as lane, other (other)}
                {#each laneSegments(lane, week.fromUtc, week.toUtc) as segment, piece (piece)}<b style:left="{segment.left}%" style:width="{segment.width}%" title={lane.sourceName}></b>{/each}
              {/each}
            </i>
          </div>
        {/if}
        <div class="axis mono"><span></span><div>{#each axis as label, index (index)}<span>{label}</span>{/each}</div></div>
      </div>
    </div>
    <div class="msg sep calc sentences">
      {#each sentences as sentence, index (index)}<span class={{ 'tx-warn': sentence.tone === 'warn', strong: sentence.tone === 'warn' }}><MonoText template={sentence.template} values={sentence.values} /></span>{' '}{/each}
    </div>
  {/if}
</section>
