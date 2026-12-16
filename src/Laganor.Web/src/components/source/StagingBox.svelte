<script lang="ts">
  import type { Machine, StagingFacts } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import MonoText from '../MonoText.svelte';
  import Segmented from '../Segmented.svelte';
  import ShareStaging from './ShareStaging.svelte';
  import type { StagingAccess } from '../../lib/sourceForm';

  interface Props {
    source: SourceDraftState;
    defaultAgent: string;
    machine: Machine | null;
  }

  let { source, defaultAgent, machine }: Props = $props();

  const form = $derived(source.form);
  const engine = $derived(source.engine);
  const engineLabel = $derived(engine?.displayName ?? '');
  const shared = $derived(engine?.requiresSharedStaging ?? false);
  const facts = $derived<StagingFacts | null>(source.staging);
  const agent = $derived(facts?.agent ?? machine);
  const shareOffered = $derived(facts?.suggestedShare != null || form.stagingAccess === 'share');
  const serverName = $derived(facts?.serverMachine ?? form.share.host);
  const accessOptions = $derived([
    { value: 'share' as StagingAccess, label: t('addSource.staging.access.share', { server: serverName }) },
    { value: 'folder' as StagingAccess, label: t('addSource.staging.access.folder') }
  ]);

  const detected = $derived.by<{ template: string; values: Record<string, string> }>(() => {
    if (facts === null || facts.location === 'unknown') {
      return { template: t('addSource.staging.detected.unknown'), values: {} as Record<string, string> };
    }
    const values = { engine: engineLabel, machine: facts.serverMachine ?? '', domain: facts.serverDomain ?? '' };
    if (facts.location === 'other-machine' && facts.serverDomain != null && facts.serverDomain !== '' && facts.serverDomain.toUpperCase() !== 'WORKGROUP') {
      return { template: t('addSource.staging.detected.other-machine-domain', { engine: engineLabel }), values };
    }
    return { template: t(`addSource.staging.detected.${facts.location}`, { engine: engineLabel }), values };
  });

  const writesAs = $derived.by<{ template: string; values: Record<string, string> }>(() => {
    if (facts === null || facts.location === 'unknown') {
      return { template: t('addSource.staging.detected.unknown'), values: {} as Record<string, string> };
    }
    if (facts.writesAs == null) {
      return { template: t('addSource.staging.writesAs.unknown'), values: {} as Record<string, string> };
    }
    return { template: t(`addSource.staging.writesAs.${facts.seenAsKind}`), values: { account: facts.writesAs, seen: facts.seenAs ?? '' } };
  });

  const thisMachine = $derived.by<{ template: string; values: Record<string, string> }>(() => {
    if (agent === null) {
      return { template: '', values: {} as Record<string, string> };
    }
    return { template: t(`addSource.staging.machine.${agent.kind}`), values: { domain: agent.domain ?? '', account: agent.account, host: agent.hostName } };
  });

  const agentPath = $derived(form.stagingAgent === '' ? defaultAgent : form.stagingAgent);
  const remote = $derived(facts !== null && facts.location === 'other-machine');
  const overSmb = $derived(remote && facts?.serverPlatform === 'windows' && agent?.operatingSystem === 'windows');

  function setAgent(value: string): void {
    const follows = form.stagingServer === agentPath;
    source.form = { ...source.form, stagingAgent: value === defaultAgent ? '' : value, stagingServer: follows ? value : form.stagingServer, stagingEdited: true };
  }
</script>

<section class="box wide" aria-label={t('addSource.staging.label')}>
  <h2>{t('addSource.staging.title')}</h2>
  {#if shared && shareOffered}
    <p class="msg">{t('addSource.staging.sharedText', { engine: engineLabel })}</p>
    <div class="f sep">
      <span id="s-access">{t('addSource.staging.access.label')}</span>
      <Segmented fill name="s-access" label={t('addSource.staging.access.label')} options={accessOptions} value={form.stagingAccess} disabled={source.busy !== null} onchange={(value: StagingAccess) => source.useShare(value === 'share')} />
    </div>
  {/if}
  {#if shared && shareOffered && form.stagingAccess === 'share'}
    <ShareStaging {source} server={serverName} />
  {:else if shared}
    {#if !shareOffered}<p class="msg">{t('addSource.staging.sharedText', { engine: engineLabel })}</p>{/if}
    <div class="f sep">
      <label for="s-stA">{t('addSource.staging.agent')}</label>
      <input id="s-stA" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.stagingAgent === '' ? defaultAgent : form.stagingAgent} aria-invalid={issueFor(source.issues, 'stagingAgent') !== null} oninput={(event) => setAgent(event.currentTarget.value)} />
      {#if issueFor(source.issues, 'stagingAgent') !== null}<p class="error">{issueFor(source.issues, 'stagingAgent')}</p>{/if}
      <label for="s-stS">{t('addSource.staging.server', { engine: engineLabel })}</label>
      <div class="stack">
        <input id="s-stS" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.stagingServer} aria-describedby="s-stS-hint" aria-invalid={issueFor(source.issues, 'stagingServer') !== null} oninput={(event) => (source.form = { ...source.form, stagingServer: event.currentTarget.value, stagingEdited: true })} />
        {#if remote && form.stagingServer.trim() === ''}
          <span id="s-stS-hint" class="warn">{t('addSource.staging.serverMissing', { engine: engineLabel })}</span>
        {:else}
          <span id="s-stS-hint" class="hint">{t('addSource.staging.serverHint', { engine: engineLabel })}</span>
        {/if}
      </div>
      {#if issueFor(source.issues, 'stagingServer') !== null}<p class="error">{issueFor(source.issues, 'stagingServer')}</p>{/if}
    </div>
  {:else}
    <p class="msg">{engine === null ? t('addSource.staging.chooseEngine') : t('addSource.staging.streamingText', { engine: engineLabel })}</p>
    {#if engine !== null}
      <div class="f sep">
        <label for="s-stA">{t('addSource.staging.local')}</label>
        <input id="s-stA" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.stagingAgent === '' ? defaultAgent : form.stagingAgent} oninput={(event) => setAgent(event.currentTarget.value)} />
      </div>
    {/if}
  {/if}
  <dl class="sep">
    <dt>{t('addSource.staging.detected')}</dt>
    <dd><MonoText template={detected.template} values={detected.values} /></dd>
    {#if shared && form.stagingAccess !== 'share'}
      <dt>{t('addSource.staging.writesAs')}</dt>
      <dd><MonoText template={writesAs.template} values={writesAs.values} /></dd>
      {#if facts?.seenAsKnownHere === false && facts.seenAs != null}
        <dd class="warn"><MonoText template={t('addSource.staging.writesAs.unknownHere')} values={{ seen: facts.seenAs }} /></dd>
      {/if}
      {#if overSmb}
        <dt>{t('addSource.staging.network')}</dt>
        <dd>{t('addSource.staging.network.smb', { engine: engineLabel })}</dd>
      {/if}
    {/if}
    <dt>{t('addSource.staging.thisMachine')}</dt>
    <dd><MonoText template={thisMachine.template} values={thisMachine.values} /></dd>
  </dl>
</section>
