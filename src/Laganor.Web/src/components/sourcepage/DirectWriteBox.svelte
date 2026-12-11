<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import Box from '../Box.svelte';
  import { api } from '../../lib/app.svelte';
  import type { Source } from '../../lib/api/types';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import { useShell } from '../../lib/context';
  import { directWriteCandidates, directWriteBlocker, directWriteRisks, type DirectWriteStep } from '../../lib/directWrite';
  import { errorOutcome } from '../../lib/errors';
  import { formatUtc } from '../../lib/format';
  import { t } from '../../lib/i18n.svelte';
  import { engineName } from '../../lib/names';
  import { hrefFor } from '../../lib/router.svelte';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';

  interface Props {
    page: SourcePageState;
    source: Source;
    canAdminister: boolean;
  }

  let { page, source, canAdminister }: Props = $props();

  const data = useShell();
  const direct = $derived(source.directWrite ?? null);
  const engine = $derived({ engine: engineName(source.engine, data.engines.data) });
  const candidates = $derived(directWriteCandidates(source, data.targets.data ?? []));
  const targetName = $derived((data.targets.data ?? []).find((target) => target.id === direct?.targetId)?.name ?? direct?.targetId ?? '');
  let step = $state<DirectWriteStep | null>(null);
  let accepted = $state<string[]>([]);
  let targetId = $state('');
  let keyName = $state('');
  let confirmation = $state('');
  let busy = $state(false);
  let resultOf = $state<OutcomeOf | null>(null);
  const result = $derived(resultOf === null ? null : resultOf());
  const blocker = $derived(directWriteBlocker(accepted, targetId, confirmation, source.name, busy));

  function begin(): void {
    step = 'risks';
    accepted = [];
    targetId = candidates.length === 1 ? (candidates[0]?.id ?? '') : '';
    keyName = '';
    confirmation = '';
    resultOf = null;
  }

  function accept(code: string, on: boolean): void {
    accepted = on ? [...accepted.filter((item) => item !== code), code] : accepted.filter((item) => item !== code);
  }

  async function enable(): Promise<void> {
    if (blocker !== null) {
      return;
    }
    busy = true;
    resultOf = null;
    try {
      await api.put<Source>(
        `/sources/${encodeURIComponent(source.id)}/direct-write`,
        { targetId, nativeEncryptionCertificate: keyName.trim() === '' ? null : keyName.trim(), acceptRisks: true, confirmSourceName: confirmation },
        { ifMatch: source.version }
      );
      await Promise.all([page.loadSource(), page.loadProtection()]);
      step = null;
      resultOf = doneOf(() => t('direct.enabled'), () => t('direct.enabledDetail', engine));
    } catch (error) {
      resultOf = errorOutcome(() => t('direct.notEnabled'), error, t);
    } finally {
      busy = false;
    }
  }

  async function disable(): Promise<void> {
    busy = true;
    resultOf = null;
    try {
      await api.delete(`/sources/${encodeURIComponent(source.id)}/direct-write`, { ifMatch: source.version });
      await Promise.all([page.loadSource(), page.loadProtection()]);
      resultOf = doneOf(() => t('direct.disabled'), () => t('direct.disabledDetail'));
    } catch (error) {
      resultOf = errorOutcome(() => t('direct.notDisabled'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<Box title={t('direct.title')} wide id="direct-write">
  {#if direct !== null}
    <div class="direct-risk" role="alert">
      <strong>{direct.nativeEncryptionCertificate != null ? t('direct.onNative', engine) : t('direct.onPlain', engine)}</strong>
      <span>{t('direct.onResponsibility')}</span>
    </div>
    <dl class="terms">
      <dt>{t('direct.target')}</dt>
      <dd><a href={hrefFor({ name: 'target', id: direct.targetId })}>{targetName}</a></dd>
      <dt>{t('direct.encryption')}</dt>
      <dd class="tx-bad strong">{#if direct.nativeEncryptionCertificate != null}{t('direct.encryptionNative', engine)} <span class="mono">{direct.nativeEncryptionCertificate}</span>{:else}{t('direct.encryptionNone')}{/if}</dd>
      <dt>{t('direct.acceptedBy')}</dt>
      <dd>{direct.acknowledgedBy}, <span class="mono">{formatUtc(direct.acknowledgedUtc)}</span></dd>
    </dl>
    {#if canAdminister}
      <div class="tb actions sep">
        <button type="button" class="pri" disabled={busy} onclick={() => void disable()}>{busy ? t('busy.saving') : t('direct.turnOff')}</button>
        <span class="sub">{t('direct.turnOffHint')}</span>
      </div>
    {/if}
  {:else if step === null}
    <p class="msg">{t('direct.off')}</p>
    {#if canAdminister}
      <div class="tb actions sep">
        <button type="button" disabled={candidates.length === 0} onclick={begin}>{t('direct.setUp')}</button>
        <span class="sub">{candidates.length === 0 ? t('direct.noCandidates') : t('direct.setUpHint', engine)}</span>
      </div>
    {/if}
  {:else}
    <p class="direct-step">{t(`direct.step.${step}`, engine)}</p>
    {#if step === 'risks'}
      <div class="direct-risk" role="alert">
        <strong>{t('direct.risksTitle')}</strong>
        <span>{t('direct.risksLead')}</span>
      </div>
      <dl class="checks">
        {#each directWriteRisks as code (code)}
          <dt>{t(`direct.risk.${code}.title`, engine)}</dt>
          <dd class="tx-bad">
            <span class="stack">
              <span>{t(`direct.risk.${code}.text`, engine)}</span>
              <label class="ack">
                <input type="checkbox" role="switch" class="sw" checked={accepted.includes(code)} onchange={(event) => accept(code, event.currentTarget.checked)} />
                <span>{t('direct.accept')}</span>
              </label>
            </span>
          </dd>
        {/each}
      </dl>
      <div class="tb actions sep">
        <button type="button" class="pri" disabled={accepted.length < directWriteRisks.length} onclick={() => (step = 'target')}>{t('direct.next')}</button>
        <button type="button" onclick={() => (step = null)}>{t('direct.cancel')}</button>
        <span class="sub" role="status">{accepted.length < directWriteRisks.length ? t('direct.acceptAll', { left: directWriteRisks.length - accepted.length }) : ''}</span>
      </div>
    {:else if step === 'target'}
      <div class="f">
        <label for="dw-target">{t('direct.target')}</label>
        <div class="stack">
          <select id="dw-target" aria-describedby="dw-target-hint" bind:value={targetId}>
            <option value="" disabled>{t('direct.pickTarget')}</option>
            {#each candidates as candidate (candidate.id)}<option value={candidate.id}>{candidate.name}</option>{/each}
          </select>
          <span class="hint" id="dw-target-hint">{t('direct.targetHint', engine)}</span>
        </div>
      </div>
      <div class="f">
        <label for="dw-key">{t('direct.key')}</label>
        <div class="stack">
          <input id="dw-key" type="text" class="mono" autocomplete="off" spellcheck="false" maxlength="128" aria-describedby="dw-key-hint" bind:value={keyName} />
          <span class="hint" id="dw-key-hint">{t('direct.keyHint', engine)}</span>
        </div>
      </div>
      <div class="tb actions sep">
        <button type="button" class="pri" disabled={targetId === ''} onclick={() => (step = 'confirm')}>{t('direct.next')}</button>
        <button type="button" onclick={() => (step = 'risks')}>{t('direct.back')}</button>
        <button type="button" onclick={() => (step = null)}>{t('direct.cancel')}</button>
      </div>
    {:else}
      <dl class="terms">
        <dt>{t('direct.target')}</dt>
        <dd>{candidates.find((candidate) => candidate.id === targetId)?.name ?? targetId}</dd>
        <dt>{t('direct.encryption')}</dt>
        <dd class="tx-bad strong">{#if keyName.trim() !== ''}{t('direct.encryptionNative', engine)} <span class="mono">{keyName.trim()}</span>{:else}{t('direct.encryptionNone')}{/if}</dd>
      </dl>
      <div class="f sep">
        <label for="dw-confirm">{t('direct.confirmLabel')}</label>
        <div class="stack">
          <input id="dw-confirm" type="text" class="mono narrow" autocomplete="off" spellcheck="false" aria-describedby="dw-confirm-hint" bind:value={confirmation} />
          <span class="hint tx-warn strong" id="dw-confirm-hint">{t('direct.confirmHint', { name: source.name })}</span>
        </div>
      </div>
      <div class="tb actions sep">
        <button type="button" class="pri danger" disabled={blocker !== null} onclick={() => void enable()}>{busy ? t('busy.saving') : t('direct.turnOn')}</button>
        <button type="button" disabled={busy} onclick={() => (step = 'target')}>{t('direct.back')}</button>
        <button type="button" disabled={busy} onclick={() => (step = null)}>{t('direct.cancel')}</button>
        <span class="sub" role="status">{blocker === null || blocker === 'busy' ? '' : t(`direct.blocker.${blocker}`)}</span>
      </div>
    {/if}
  {/if}
  <ActionResult outcome={result} tasks={false} />
</Box>
