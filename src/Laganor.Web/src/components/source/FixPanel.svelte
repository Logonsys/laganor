<script lang="ts">
  import { untrack } from 'svelte';
  import ActionResult from '../ActionResult.svelte';
  import { done, failed, running, type ActionOutcome } from '../../lib/actionResult';
  import type { PreflightCheck } from '../../lib/api/types';
  import { saveText } from '../../lib/download';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import MonoText from '../MonoText.svelte';
  import Segmented from '../Segmented.svelte';

  interface Props {
    source: SourceDraftState;
    check: PreflightCheck;
    canAdminister: boolean;
  }

  let { source, check, canAdminister }: Props = $props();

  const fix = $derived(source.fix);
  const twoParts = $derived(fix !== null && fix.serverCommands.length > 0);
  const layoutOptions = $derived(
    (fix?.layouts ?? []).map((layout, index) => {
      const label = layout === 'server-share' ? t('addSource.fix.layout.server-share', { server: fix?.serverName ?? '' }) : t('addSource.fix.layout.agent-share');
      return { value: layout, label: index === 0 ? t('addSource.fix.layout.recommended', { layout: label }) : label };
    })
  );
  const pathsInUse = $derived.by(() => {
    const paths = fix?.paths;
    if (paths == null) {
      return false;
    }
    const agent = source.form.stagingAgent === '' ? (source.staging?.defaultStagingDirectory ?? '') : source.form.stagingAgent;
    return agent === paths.agentDirectory && source.form.stagingServer === (paths.serverDirectory ?? '');
  });
  const resultKey = $derived.by(() => {
    const failure = source.failure;
    if (source.busy === 'apply') {
      return 'running';
    }
    if (failure !== null && (failure.action === 'apply' || failure.action === 'script')) {
      return `failed:${failure.action}:${failure.error.code}:${failure.error.title}`;
    }
    return source.applied !== null ? 'done' : '';
  });
  const outcome = $derived.by<ActionOutcome | null>(() => {
    const key = resultKey;
    void i18n.language;
    return untrack(() => {
      const failure = source.failure;
      if (key === 'running') {
        return running(t('addSource.fix.applying'));
      }
      if (key.startsWith('failed:') && failure !== null) {
        return failed(t(failure.action === 'script' ? 'addSource.fix.notDownloaded' : 'addSource.fix.notApplied'), failure.error.title, null, failure.error.code === '' ? null : failure.error.code);
      }
      return key === 'done' ? done(t('addSource.fix.appliedTitle'), t('addSource.fix.applied')) : null;
    });
  });

  async function download(part: 'agent' | 'server'): Promise<void> {
    const file = await source.script(part);
    if (file !== null) {
      saveText(file.name, file.text, 'text/plain');
    }
  }
</script>

<div class="fixpanel sep" id="s-fix">
  <span class="heading">{t('addSource.fix.title', { check: check.name })}</span>
  {#if fix === null}
    <span class="summary">{t('state.loading')}</span>
  {:else}
    {#if layoutOptions.length > 1}
      <Segmented name="s-fix-layout" label={t('addSource.fix.layout.label')} options={layoutOptions} value={fix.layout ?? fix.layouts?.[0] ?? ''} disabled={source.busy !== null} onchange={(value: string) => void source.chooseLayout(value)} />
    {/if}
    <span class="summary"><MonoText template={fix.summary.template} values={fix.summary.values} /></span>
    {#if fix.applyBlocked != null}
      <span class="summary"><MonoText template={fix.applyBlocked.template} values={fix.applyBlocked.values} /></span>
    {/if}
    {#if fix.checklist.length > 0}
      <ol>
        {#each fix.checklist as item, index (index)}
          <li><MonoText template={item.template} values={item.values} /></li>
        {/each}
      </ol>
    {/if}
    <div class="tb">
      <button type="button" class="pri" disabled={!fix.canApply || !canAdminister || source.busy !== null} onclick={() => void source.applyFix()}>{source.busy === 'apply' ? t('addSource.fix.applyingButton') : t('addSource.fix.apply')}</button>
      {#if twoParts}
        <button type="button" disabled={source.busy !== null} onclick={() => void download('server')}>{t('addSource.fix.downloadServer', { server: fix.serverName ?? '' })}</button>
        {#if fix.commands.length > 0}<button type="button" disabled={source.busy !== null} onclick={() => void download('agent')}>{t('addSource.fix.downloadAgent')}</button>{/if}
      {:else}
        <button type="button" disabled={source.busy !== null || fix.commands.length === 0} onclick={() => void download('agent')}>{t('addSource.fix.download')}</button>
      {/if}
      <button type="button" aria-expanded={source.showCommands} aria-controls="s-fix-commands" onclick={() => (source.showCommands = !source.showCommands)}>{source.showCommands ? t('addSource.fix.hideCommands') : t('addSource.fix.showCommands')}</button>
      {#if fix.paths != null && !fix.canApply}
        <button type="button" disabled={source.busy !== null || pathsInUse} aria-describedby={pathsInUse ? 's-fix-paths' : undefined} onclick={() => source.usePaths()}>{t('addSource.fix.usePaths')}</button>
      {/if}
    </div>
    {#if fix.paths != null && !fix.canApply && pathsInUse}
      <span id="s-fix-paths" class="hint" role="status">{t('addSource.fix.pathsInUse')}</span>
    {/if}
    <ActionResult {outcome} tasks={false} />
    {#if source.showCommands}
      <div class="stack" id="s-fix-commands">
        {#if fix.commands.length === 0 && !twoParts}<span class="summary">{t('addSource.fix.noCommands')}</span>{/if}
        {#if twoParts}
          <span class="commands-title">{t('addSource.fix.onServer', { server: fix.serverName ?? '' })}</span>
          <pre class="commands">{fix.serverCommands.join('\n')}</pre>
          <span class="commands-title">{t('addSource.fix.undo')}</span>
          <pre class="commands">{fix.serverUndo.join('\n')}</pre>
          {#if fix.commands.length > 0}<span class="commands-title">{t('addSource.fix.onThisMachine')}</span>{/if}
        {/if}
        {#if fix.commands.length > 0}
          <pre class="commands">{fix.commands.join('\n')}</pre>
          <span class="commands-title">{t('addSource.fix.undo')}</span>
          <pre class="commands">{fix.undo.join('\n')}</pre>
        {/if}
      </div>
    {/if}
  {/if}
</div>
