<script lang="ts">
  import { api, chooseLanguage } from '../../lib/app.svelte';
  import type { Clock, ClockSettings, ScheduleSettings, TimeZones } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { formatClock } from '../../lib/format';
  import { i18n, t, type Language } from '../../lib/i18n.svelte';
  import { issueFor, issuesFromError, offsetLabel, type FieldIssue } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';
  import MonoText from '../MonoText.svelte';
  import Segmented from '../Segmented.svelte';

  interface Props {
    wizard: WizardState;
  }

  let { wizard }: Props = $props();

  let zones = $state<TimeZones | null>(null);
  let zone = $state('');
  let clock = $state<Clock | null>(null);
  let clockSettings = $state<ClockSettings | null>(null);
  let clockVersion = $state(0);
  let server = $state('');
  let busy = $state(false);
  let clockBusy = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let failure = $state<string | null>(null);
  let saved = $state<string | null>(null);

  const enabled = $derived(wizard.progress !== null);
  const boxState = $derived(wizard.stepState(3));

  const languageOptions = $derived<{ value: Language; label: string; lang: string }[]>([
    { value: 'en', label: t('language.en'), lang: 'en' },
    { value: 'tr', label: t('language.tr'), lang: 'tr' }
  ]);

  const clockTemplate = $derived(clock === null ? null : t(`wizard.clock.${clock.state}`));
  const clockValues = $derived<Record<string, string>>(
    clock === null
      ? {}
      : {
          time: formatClock(new Date(clock.serverUtc)),
          offset: t('wizard.clock.seconds', { value: i18n.number(Math.abs(clock.offsetSeconds ?? 0), 1) }),
          server: clock.server ?? ''
        }
  );
  const clockTone = $derived(clock !== null && (clock.state === 'skewed' || clock.state === 'unreachable'));

  async function load(): Promise<void> {
    if (!enabled) {
      return;
    }
    try {
      const [zoneList, settings] = await Promise.all([api.get<TimeZones>('/system/time-zones'), api.get<ClockSettings>('/settings/clock')]);
      zones = zoneList.data;
      clockSettings = settings.data;
      clockVersion = Number((settings.etag ?? '"0"').replaceAll('"', ''));
      server = settings.data.server ?? '';
      const progress = wizard.progress;
      if (zone === '' && progress !== null) {
        zone = progress.timeZoneSaved ? progress.timeZone : progress.machineTimeZone;
      }
      await refreshClock();
    } catch (error) {
      failure = describeError(error, t).title;
    }
  }

  async function refreshClock(): Promise<void> {
    clockBusy = true;
    try {
      clock = (await api.get<Clock>('/system/clock')).data;
    } catch (error) {
      failure = describeError(error, t).title;
    } finally {
      clockBusy = false;
    }
  }

  async function saveZone(): Promise<void> {
    busy = true;
    failure = null;
    saved = null;
    try {
      const current = await api.get<ScheduleSettings>('/settings/schedule');
      await api.put('/settings/schedule', { ...current.data, timeZone: zone }, { ifMatch: current.etag });
      saved = zone;
      await wizard.refresh();
    } catch (error) {
      failure = describeError(error, t).title;
    } finally {
      busy = false;
    }
  }

  async function saveClock(nextEnabled: boolean, nextServer: string): Promise<void> {
    clockBusy = true;
    issues = [];
    failure = null;
    try {
      const response = await api.put<ClockSettings>('/settings/clock', { enabled: nextEnabled, server: nextServer.trim() }, { ifMatch: clockVersion });
      clockSettings = response.data;
      clockVersion = Number((response.etag ?? '"0"').replaceAll('"', ''));
      server = response.data.server ?? '';
      await refreshClock();
    } catch (error) {
      issues = issuesFromError(error, { 'clock.server': 'server' });
      failure = issues.length > 0 ? null : describeError(error, t).title;
      document.getElementById('w-ntp')?.focus();
    } finally {
      clockBusy = false;
    }
  }

  let attempted = false;

  $effect(() => {
    if (enabled && !attempted) {
      attempted = true;
      void load();
    }
  });
</script>

<section class="box" id="step-3" aria-label={t('wizard.time.label')}>
  <h2>{t('wizard.time.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <div class="f">
    <span id="w-lang">{t('wizard.time.language')}</span>
    <Segmented fill name="w-language" label={t('wizard.time.language')} options={languageOptions} value={i18n.language} onchange={(value) => void chooseLanguage(value)} />
    <label for="w-tz">{t('wizard.time.zone')}</label>
    <div class="stack">
      <div class="row">
        <select id="w-tz" bind:value={zone} disabled={!enabled || zones === null || busy} aria-describedby={enabled ? undefined : 'w-time-after'}>
          {#if zones !== null}
            {#each zones.zones as option (option.id)}
              <option value={option.id}>{t(option.id === zones.machine ? 'wizard.time.zoneMachine' : 'wizard.time.zoneOption', { zone: option.id, offset: offsetLabel(option.offsetMinutes) })}</option>
            {/each}
          {/if}
        </select>
        <div class="tb"><button type="button" disabled={!enabled || zone === '' || busy} onclick={() => void saveZone()}>{t('wizard.time.save')}</button></div>
      </div>
      {#if !enabled}<span class="hint" id="w-time-after">{t('wizard.time.afterAdmin')}</span>{/if}
      {#if saved !== null}<span class="hint" role="status">{t('wizard.time.saved', { zone: saved })}</span>{/if}
    </div>
    <span>{t('wizard.time.clock')}</span>
    <span class={['value', { warn: clockTone }]} role="status">
      {#if clock !== null && clockTemplate !== null}<MonoText template={clockTemplate} values={clockValues} />{:else if enabled}{t('wizard.clock.loading')}{:else}{t('wizard.time.afterAdmin')}{/if}
    </span>
    <label for="w-ntp">{t('wizard.clock.server')}</label>
    <div class="stack">
      <div class="row">
        <input id="w-ntp" type="text" class="mono" spellcheck="false" autocapitalize="none" bind:value={server} disabled={!enabled || clockBusy || clockSettings?.enabled === false} aria-invalid={issueFor(issues, 'server') !== null} aria-describedby="w-ntp-hint{issueFor(issues, 'server') === null ? '' : ' w-ntp-error'}" />
        <div class="tb">
          <button type="button" disabled={!enabled || clockBusy || clockSettings === null || server.trim() === (clockSettings.server ?? '')} onclick={() => void saveClock(clockSettings?.enabled ?? true, server)}>{t('wizard.clock.save')}</button>
          <button type="button" disabled={!enabled || clockBusy} onclick={() => void refreshClock()}>{t('wizard.clock.check')}</button>
        </div>
      </div>
      <span class="hint" id="w-ntp-hint">{t('wizard.clock.serverHint')}</span>
    </div>
    {#if issueFor(issues, 'server') !== null}<p class="error" id="w-ntp-error">{issueFor(issues, 'server')}</p>{/if}
  </div>
  <div class="swl sep">
    <label><span>{t('wizard.clock.enabled')}</span><input type="checkbox" role="switch" class="sw" checked={clockSettings?.enabled ?? true} disabled={!enabled || clockBusy || clockSettings === null} onchange={(event) => void saveClock(event.currentTarget.checked, clockSettings?.server ?? server)} /></label>
  </div>
  {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
  <p class="msg sep">{t('wizard.time.text')}</p>
</section>
