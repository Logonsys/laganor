<script lang="ts">
  import { tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { SetupProgress } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { readFileText, saveText } from '../../lib/download';
  import { displayVersion } from '../../lib/display';
  import { formatUtc } from '../../lib/format';
  import { t } from '../../lib/i18n.svelte';
  import { firstIssueField, issueFor, issuesFromError, validatePassphrase, type FieldIssue } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';
  import MonoText from '../MonoText.svelte';
  import RecoverySheet from '../RecoverySheet.svelte';

  interface Props {
    wizard: WizardState;
  }

  let { wizard }: Props = $props();

  let passphrase = $state('');
  let passphraseAgain = $state('');
  let exported = $state<string | null>(null);
  let confirmDocument = $state<string | null>(null);
  let confirmName = $state<string | null>(null);
  let confirmPassphrase = $state('');
  let busy = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let failure = $state<string | null>(null);
  let printing = $state(false);
  let printedUtc = $state(new Date());
  let fileInput = $state<HTMLInputElement | null>(null);
  let chooseButton = $state<HTMLButtonElement | null>(null);

  const progress = $derived(wizard.progress);
  const keyId = $derived(progress?.keyId ?? null);
  const enabled = $derived(progress !== null && keyId !== null);
  const boxState = $derived(wizard.stepState(5));
  const confirmed = $derived(progress?.escrowConfirmed ?? false);
  const hasExport = $derived(exported !== null || (progress?.escrowExported ?? false));
  const key = $derived(wizard.activeKey);
  const ids: Record<string, string> = { passphrase: 'w-pp', passphraseAgain: 'w-pp2', document: 'w-pp-file', confirmPassphrase: 'w-pp3' };

  $effect(() => {
    if (confirmed && (exported !== null || passphrase !== '' || passphraseAgain !== '' || confirmPassphrase !== '')) {
      exported = null;
      passphrase = '';
      passphraseAgain = '';
      confirmPassphrase = '';
      confirmDocument = null;
    }
  });

  async function focusFirst(): Promise<void> {
    await tick();
    const field = firstIssueField(issues, ['passphrase', 'passphraseAgain', 'document', 'confirmPassphrase']);
    if (field === 'document') {
      chooseButton?.focus();
    } else if (field !== null) {
      document.getElementById(ids[field] ?? '')?.focus();
    }
  }

  async function exportDocument(): Promise<string | null> {
    if (keyId === null) {
      return null;
    }
    if (exported !== null) {
      return exported;
    }
    issues = validatePassphrase(passphrase, passphraseAgain, t);
    failure = null;
    if (issues.length > 0) {
      await focusFirst();
      return null;
    }
    busy = true;
    try {
      exported = (await api.post<string>(`/keys/${encodeURIComponent(keyId)}/escrow`, { passphrase }, { text: true })).data;
      await wizard.refresh();
      return exported;
    } catch (error) {
      issues = issuesFromError(error);
      failure = issues.length > 0 ? null : describeError(error, t).title;
      await focusFirst();
      return null;
    } finally {
      busy = false;
    }
  }

  async function download(): Promise<void> {
    const document = await exportDocument();
    if (document !== null && keyId !== null) {
      saveText(`laganor-key-${keyId.replaceAll('-', '')}.json`, document);
    }
  }

  async function print(): Promise<void> {
    const document = await exportDocument();
    if (document === null) {
      return;
    }
    printedUtc = new Date();
    printing = true;
    await tick();
    window.print();
  }

  async function chooseFile(event: Event & { currentTarget: HTMLInputElement }): Promise<void> {
    const input = event.currentTarget;
    const file = input.files?.[0];
    confirmDocument = null;
    confirmName = null;
    if (file !== undefined) {
      try {
        confirmDocument = await readFileText(file);
        confirmName = file.name;
        await tick();
        document.getElementById('w-pp3')?.focus();
      } catch (error) {
        failure = describeError(error, t).title;
      }
    }
    input.value = '';
  }

  async function confirm(): Promise<void> {
    if (keyId === null) {
      return;
    }
    issues = [];
    failure = null;
    if (confirmDocument === null) {
      issues = [{ field: 'document', text: t('wizard.escrow.fileRequired') }];
      await focusFirst();
      return;
    }
    busy = true;
    try {
      await api.post(`/keys/${encodeURIComponent(keyId)}/escrow/confirm`, { document: confirmDocument, passphrase: confirmPassphrase });
      confirmPassphrase = '';
      confirmDocument = null;
      await wizard.refresh();
    } catch (error) {
      issues = issuesFromError(error, { passphrase: 'confirmPassphrase' });
      failure = issues.length > 0 ? null : describeError(error, t).title;
      if (failure !== null) {
        document.getElementById('w-pp3')?.focus();
      } else {
        await focusFirst();
      }
    } finally {
      busy = false;
    }
  }

  async function setSkipped(skipped: boolean): Promise<void> {
    const current = wizard.progress;
    if (current === null) {
      return;
    }
    failure = null;
    try {
      wizard.progress = (await api.put<SetupProgress>('/setup/escrow-skip', { skipped }, { ifMatch: current.version })).data;
    } catch (error) {
      failure = describeError(error, t).title;
    }
  }

  const describedBy = (field: string): string | undefined => (issueFor(issues, field) === null ? undefined : `${ids[field]}-error`);
</script>

<svelte:window onafterprint={() => (printing = false)} />

<section class="box wide" id="step-5" aria-label={t('wizard.escrow.label')}>
  <h2>{t('wizard.escrow.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <p class="msg warn">{t('wizard.escrow.warning')}</p>
  <dl class="sep">
    <dt>{t('wizard.escrow.stepA')}</dt><dd>{t('wizard.escrow.stepAText')}</dd>
    <dt>{t('wizard.escrow.stepB')}</dt><dd>{t('wizard.escrow.stepBText')}</dd>
    <dt>{t('wizard.escrow.stepC')}</dt><dd>{t('wizard.escrow.stepCText')}</dd>
  </dl>
  <div class="f sep">
    <label for="w-pp">{t('wizard.escrow.passphrase')}</label>
    <input id="w-pp" type="password" class="narrow" autocomplete="new-password" bind:value={passphrase} disabled={!enabled || busy || confirmed || exported !== null} aria-invalid={issueFor(issues, 'passphrase') !== null} aria-describedby={describedBy('passphrase')} />
    {#if issueFor(issues, 'passphrase') !== null}<p class="error" id="w-pp-error">{issueFor(issues, 'passphrase')}</p>{/if}
    <label for="w-pp2">{t('wizard.escrow.passphraseAgain')}</label>
    <input id="w-pp2" type="password" class="narrow" autocomplete="new-password" bind:value={passphraseAgain} disabled={!enabled || busy || confirmed || exported !== null} aria-invalid={issueFor(issues, 'passphraseAgain') !== null} aria-describedby={describedBy('passphraseAgain')} />
    {#if issueFor(issues, 'passphraseAgain') !== null}<p class="error" id="w-pp2-error">{issueFor(issues, 'passphraseAgain')}</p>{/if}
    <span>{t('wizard.escrow.export')}</span>
    <div class="stack">
      <div class="tb">
        <button type="button" class="pri" disabled={!enabled || busy || confirmed} onclick={() => void download()}>{t('wizard.escrow.exportButton')}</button>
        <button type="button" disabled={!enabled || busy || confirmed} onclick={() => void print()}>{t('wizard.escrow.print')}</button>
      </div>
      {#if progress?.escrowExported && key?.escrow.exportedUtc}<span class="hint"><MonoText template={t('wizard.escrow.exported')} values={{ time: formatUtc(key.escrow.exportedUtc) }} /></span>{/if}
      {#if !enabled}<span class="hint">{progress === null ? t('wizard.time.afterAdmin') : t('wizard.escrow.needKey')}</span>{/if}
    </div>
    <span>{t('wizard.escrow.confirm')}</span>
    <div class="stack">
      <div class="stack">
        <input bind:this={fileInput} class="sr-only" type="file" tabindex="-1" accept=".json,application/json" aria-hidden="true" onchange={(event) => void chooseFile(event)} />
        <div class="tb"><button bind:this={chooseButton} id="w-pp-file" type="button" disabled={!enabled || !hasExport || busy || confirmed} onclick={() => fileInput?.click()} aria-describedby="w-pp-file-state">{t('wizard.escrow.choose')}</button></div>
        <span class={['hint', { mono: confirmName !== null }]} id="w-pp-file-state">{confirmed && key?.escrow.confirmedUtc ? '' : confirmName ?? (hasExport ? '' : t('wizard.escrow.afterExport'))}</span>
      </div>
      {#if confirmed && key?.escrow.confirmedUtc}<span class="hint" role="status"><MonoText template={t('wizard.escrow.confirmed')} values={{ time: formatUtc(key.escrow.confirmedUtc) }} /></span>{/if}
    </div>
    {#if issueFor(issues, 'document') !== null}<p class="error" id="w-pp-file-error">{issueFor(issues, 'document')}</p>{/if}
    {#if confirmDocument !== null && !confirmed}
      <label for="w-pp3">{t('wizard.escrow.confirmPassphrase')}</label>
      <div class="row">
        <input id="w-pp3" type="password" class="narrow grow" autocomplete="off" bind:value={confirmPassphrase} disabled={busy} aria-invalid={issueFor(issues, 'confirmPassphrase') !== null} aria-describedby={describedBy('confirmPassphrase')} />
        <div class="tb"><button type="button" class="pri" disabled={busy || confirmPassphrase === ''} onclick={() => void confirm()}>{t('wizard.escrow.confirmButton')}</button></div>
      </div>
      {#if issueFor(issues, 'confirmPassphrase') !== null}<p class="error" id="w-pp3-error">{issueFor(issues, 'confirmPassphrase')}</p>{/if}
    {/if}
  </div>
  {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
  <div class="swl sep">
    <label><span>{t('wizard.escrow.skip')}</span><input type="checkbox" role="switch" class="sw" checked={progress?.escrowSkipped ?? false} disabled={!enabled || confirmed} onchange={(event) => void setSkipped(event.currentTarget.checked)} /></label>
  </div>
</section>

{#if printing && exported !== null && keyId !== null}
  <RecoverySheet document={exported} {keyId} createdUtc={key?.createdUtc ?? null} hostName={wizard.status?.hostName ?? ''} product={`Laganor ${wizard.status === null ? '' : displayVersion(wizard.status.version)}`} {printedUtc} />
{/if}
