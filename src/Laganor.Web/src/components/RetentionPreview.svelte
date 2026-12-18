<script lang="ts">
  import { i18n, t } from '../lib/i18n.svelte';
  import { maxKeepPerDay, type RetentionFields, type TierKey } from '../lib/retention';
  import { calendarToday, daysPreview, keptByDays, keptOfDay, tierPreview, type PreviewSchedule } from '../lib/retentionPreview';
  import { wholeNumber } from '../lib/targetForm';

  interface Props {
    fields: RetentionFields;
    zone?: string;
    schedule?: PreviewSchedule;
  }

  let { fields, zone, schedule }: Props = $props();

  const today = $derived(calendarToday(zone));
  const perDay = $derived(schedule?.perDay ?? null);
  const assumed = $derived(perDay ?? Math.min(maxKeepPerDay, Math.max(1, wholeNumber(fields.keepPerDay) ?? 1)));
  const tiers = $derived(tierPreview(fields, today, perDay === null ? undefined : schedule?.days, assumed));
  const times = $derived(perDay !== null && perDay > 1 && (schedule?.times?.length ?? 0) === perDay ? schedule!.times! : null);
  const kept = $derived(assumed > 1 ? keptOfDay(fields, assumed) : 1);
  const days = $derived(daysPreview(fields, today));
  const overlap = $derived(tiers !== null && tiers.rows.reduce((sum, row) => sum + row.count, 0) > tiers.total);

  function date(value: Date, withYear: boolean): string {
    return new Intl.DateTimeFormat(i18n.language, { timeZone: 'UTC', day: 'numeric', month: 'short', ...(withYear ? { year: 'numeric' } : {}) }).format(value);
  }

  function timesOf(key: TierKey, all: readonly string[]): string {
    if (key !== 'keepDaily') {
      return all[0]!;
    }
    const newest = all.slice(all.length - kept);
    return newest.length <= 6 ? newest.join(' ') : t('retention.preview.timesSpan', { first: newest[0]!, last: newest[newest.length - 1]! });
  }

  function rowLabel(key: TierKey): string {
    return key === 'keepDaily' && kept > 1 ? t('retention.preview.row.keepDailyMany', { count: i18n.number(kept) }) : t(`retention.preview.row.${key}`);
  }

  function range(first: Date, last: Date): string {
    const withYear = first.getUTCFullYear() !== today.getUTCFullYear() || last.getUTCFullYear() !== today.getUTCFullYear();
    return first.getTime() === last.getTime() ? date(last, withYear) : t('retention.preview.range', { first: date(first, withYear), last: date(last, withYear) });
  }
</script>

{#if tiers !== null}
  <div class="retention-preview sep" role="group" aria-label={t('retention.preview.title', { today: date(today, true) })}>
    <p class="msg">{t('retention.preview.title', { today: date(today, true) })}{#if perDay === null}{' '}<span class="sub">{i18n.plural('retention.preview.tiersAssumed', assumed)}</span>{:else if perDay === 1}{' '}<span class="sub">{t('retention.preview.tiersOnce')}</span>{/if}</p>
    {#if perDay !== null && perDay > 1 && kept < perDay && tiers.rows.some((row) => row.key === 'keepDaily')}
      <p class="msg warn" role="status">{i18n.plural('retention.preview.tiersMany', kept, { count: i18n.number(perDay), kept: i18n.number(kept) })}</p>
    {/if}
    <table>
      <tbody>
        {#each tiers.rows as row (row.key)}
          <tr>
            <th scope="row">{rowLabel(row.key)}</th>
            <td class="wrap">{range(row.first, row.last)}</td>
            {#if times !== null}<td class="mono wrap">{timesOf(row.key, times)}</td>{/if}
            <td class="n">{i18n.plural('retention.preview.backups', row.count)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    <p class="msg">{i18n.plural('retention.preview.total', tiers.total, { oldest: date(tiers.oldest, true) })}{#if overlap}{' '}{t('retention.preview.overlap')}{/if}</p>
  </div>
{:else if days !== null}
  <p class="msg sep">
    {i18n.plural('retention.preview.days', days.count, { today: date(today, true), first: date(days.first, days.first.getUTCFullYear() !== today.getUTCFullYear()) })}
    {#if perDay === null}
      {t('retention.preview.daysAll', { one: i18n.number(days.count), four: i18n.number(days.count * 4) })}
    {:else}
      {i18n.plural('retention.preview.daysJob', perDay, { total: i18n.number(keptByDays(days.count, schedule!)) })}
    {/if}
  </p>
{/if}
