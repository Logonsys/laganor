<script lang="ts">
  import { untrack } from 'svelte';
  import ActionResult from '../ActionResult.svelte';
  import StateMessage from '../StateMessage.svelte';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import { api } from '../../lib/app.svelte';
  import type { UpdateSettings, Updates } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { formatUtc } from '../../lib/format';
  import { t } from '../../lib/i18n.svelte';
  import { Resource } from '../../lib/resource.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import { updateState, updateHowTo } from '../../lib/updates';
  import { versionFromETag } from '../../lib/api/client';

  interface Props {
    administrator: boolean;
    runMode: string | null;
    onchecked?: () => void;
  }

  let { administrator, runMode, onchecked }: Props = $props();

  const status = new Resource<Updates>();
  const settings = new Resource<{ value: UpdateSettings; version: number }>();
  let enabled = $state(true);
  let feed = $state('');
  let baseVersion = -1;
  let busy = $state<'save' | 'check' | null>(null);
  let issues = $state<FieldIssue[]>([]);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());
  const shown = $derived(status.data === null ? null : updateState(status.data, t));
  const stored = $derived(settings.data);
  const dirty = $derived(stored !== null && (enabled !== (stored.value.enabled ?? true) || feed.trim() !== (stored.value.feed ?? '')));
  const feedIssue = $derived(issueFor(issues, 'feed'));

  async function loadStatus(): Promise<void> {
    await status.load(async () => (await api.get<Updates>('/system/updates')).data);
  }

  async function loadSettings(): Promise<void> {
    await settings.load(async () => {
      const response = await api.get<UpdateSettings>('/settings/updates');
      return { value: response.data, version: versionFromETag(response.etag) ?? 0 };
    });
  }

  $effect(() => {
    untrack(() => void Promise.all([loadStatus(), loadSettings()]));
  });

  $effect(() => {
    const current = settings.data;
    if (current !== null && current.version !== baseVersion) {
      untrack(() => {
        baseVersion = current.version;
        enabled = current.value.enabled ?? true;
        feed = current.value.feed ?? '';
        issues = [];
      });
    }
  });

  async function save(): Promise<void> {
    if (stored === null) {
      return;
    }
    busy = 'save';
    resultOf = null;
    try {
      await api.put<UpdateSettings>('/settings/updates', { enabled, feed: feed.trim() }, { ifMatch: stored.version });
      issues = [];
      resultOf = doneOf(() => t('result.saved'), () => (enabled ? t('updates.done.on') : t('updates.done.off')));
    } catch (error) {
      issues = issuesFromError(error);
      resultOf = feedIssueOf(issues) ? failedOf(() => t('result.notSaved'), () => t('result.fixFields')) : errorOutcome(() => t('result.notSaved'), error, t);
    } finally {
      await Promise.all([loadSettings(), loadStatus()]);
      busy = null;
    }
  }

  function feedIssueOf(list: FieldIssue[]): boolean {
    return issueFor(list, 'feed') !== null;
  }

  async function checkNow(): Promise<void> {
    busy = 'check';
    resultOf = null;
    try {
      const result = (await api.post<Updates>('/system/updates/check')).data;
      status.data = result;
      const text = updateState(result, t).text;
      resultOf = result.state === 'unreachable' || result.state === 'invalid'
        ? failedOf(() => t('updates.done.notChecked'), () => text, null, result.error ?? null)
        : doneOf(() => t('updates.done.checked'), () => text);
      onchecked?.();
    } catch (error) {
      resultOf = errorOutcome(() => t('updates.done.notChecked'), error, t);
    } finally {
      busy = null;
    }
  }
</script>

<section class="box wide" aria-label={t('updates.title')}>
  <h2>{t('updates.title')}</h2>
  {#if status.data === null || shown === null}
    <StateMessage status={status.status} error={status.error} />
  {:else}
    {const info = $derived(status.data)}
    <p class="msg">{t('updates.intro')}</p>
    <div class="f sep">
      <span>{t('updates.row.state')}</span>
      <div class="stack">
        <span class={[shown.tone === 'none' ? undefined : `tx-${shown.tone}`, { strong: shown.tone !== 'none' }]}>{shown.text}</span>
        {#if info.state === 'available'}
          <span class="hint">{updateHowTo(runMode, t)}</span>
          {#if info.notes}<a href={info.notes} rel="noopener noreferrer" target="_blank">{t('updates.notes', { version: info.latestVersion ?? '' })}</a>{/if}
        {/if}
      </div>

      <span>{t('updates.row.version')}</span>
      <span class="mono">{info.currentVersion}</span>

      {#if info.latestVersion}
        <span>{t('updates.row.latest')}</span>
        <span class="mono">{info.latestVersion}{#if info.published} <span class="sub">({formatUtc(info.published)})</span>{/if}</span>
      {/if}

      <span>{t('updates.row.checked')}</span>
      <span class={{ mono: info.checkedUtc != null }}>{info.checkedUtc == null ? t('updates.checked.never') : formatUtc(info.checkedUtc)}</span>

      {#if administrator && stored !== null}
        <span>{t('updates.form.enabled')}</span>
        <div class="stack">
          <label class="opt"><input id="up-enabled" type="checkbox" role="switch" class="sw" bind:checked={enabled} disabled={busy !== null} aria-describedby="up-enabled-hint" /><span class="sr-only">{t('updates.form.enabled')}</span></label>
          <span class="hint" id="up-enabled-hint">{t('updates.form.enabledHint')}</span>
        </div>

        <label for="up-feed">{t('updates.form.feed')}</label>
        <div class="stack">
          <input id="up-feed" type="url" class="mono" autocomplete="off" spellcheck="false" maxlength="2048" bind:value={feed} disabled={busy !== null || !enabled} aria-invalid={feedIssue !== null} />
          {#if feedIssue !== null}<span class="error-line">{feedIssue}</span>{:else}<span class="hint">{t('updates.form.feedHint')}</span>{/if}
        </div>

        <span></span>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null || !dirty} onclick={() => void save()}>{busy === 'save' ? t('busy.saving') : t('updates.form.save')}</button>
          <button type="button" disabled={busy !== null || dirty || stored.value.enabled === false || status.data?.error === 'updates.no-key'} onclick={() => void checkNow()}>{busy === 'check' ? t('busy.checking') : t('updates.checkNow')}</button>
        </div>
      {/if}
    </div>
    <ActionResult {outcome} tasks={false} />
  {/if}
</section>
