<script lang="ts">
  import { onDestroy, tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import { describeError, errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { readFileText, saveText } from '../../lib/download';
  import { displayVersion } from '../../lib/display';
  import { formatUtcDay, formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { reconfirmChoices, tinyKeyId, withCurrent } from '../../lib/keys';
  import type { KeysPageState } from '../../lib/keysPage.svelte';
  import { issueFor, issuesFromError, validatePassphrase, type FieldIssue } from '../../lib/setup';
  import { useShell } from '../../lib/context';
  import MonoText from '../MonoText.svelte';
  import RecoverySheet from '../RecoverySheet.svelte';

  interface Props {
    page: KeysPageState;
    hostName: string;
    onchanged: () => Promise<void>;
  }

  let { page, hostName, onchanged }: Props = $props();

  const data = useShell();
  const key = $derived(page.selected);
  const settings = $derived(page.settings.data?.value ?? null);
  const months = $derived(settings?.escrowReconfirmMonths ?? 6);

  let confirmDocument = $state<string | null>(null);
  let fileName = $state<string | null>(null);
  let passphrase = $state('');
  let exportPassphrase = $state('');
  let exportAgain = $state('');
  let exported = $state<{ keyId: string; document: string } | null>(null);
  let busy = $state<'confirm' | 'export' | null>(null);
  let failure = $state<string | null>(null);
  let result = $state<{ at: 'row' | 'export'; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(result === null ? null : result.outcomeOf());
  const settingsOutcome = $derived(page.settingsResult?.box === 'escrow' ? page.settingsResult.outcomeOf() : null);
  let issues = $state<FieldIssue[]>([]);
  let printing = $state(false);
  let printedUtc = $state(new Date());
  let fileInput = $state<HTMLInputElement | null>(null);
  let chooseButton = $state<HTMLButtonElement | null>(null);
  let seenFocus = 0;

  $effect(() => {
    if (page.focusConfirm !== seenFocus) {
      seenFocus = page.focusConfirm;
      void tick().then(() => chooseButton?.focus());
    }
  });

  $effect(() => {
    if (key !== null && exported !== null && exported.keyId !== key.id) {
      exported = null;
    }
  });

  onDestroy(() => {
    confirmDocument = null;
    passphrase = '';
    exportPassphrase = '';
    exportAgain = '';
    exported = null;
  });

  async function chooseFile(event: Event & { currentTarget: HTMLInputElement }): Promise<void> {
    const input = event.currentTarget;
    const file = input.files?.[0];
    confirmDocument = null;
    fileName = null;
    failure = null;
    result = null;
    if (file !== undefined) {
      try {
        confirmDocument = await readFileText(file);
        fileName = file.name;
        await tick();
        document.getElementById('k-pass')?.focus();
      } catch (error) {
        failure = describeError(error, t).title;
      }
    }
    input.value = '';
  }

  async function confirm(): Promise<void> {
    if (key === null) {
      return;
    }
    issues = [];
    failure = null;
    result = null;
    if (confirmDocument === null) {
      issues = [{ field: 'document', text: t('keys.escrowBox.fileRequired') }];
      chooseButton?.focus();
      return;
    }
    busy = 'confirm';
    const shortId = tinyKeyId(key.id);
    try {
      await api.post(`/keys/${encodeURIComponent(key.id)}/escrow/confirm`, { document: confirmDocument, passphrase });
      result = { at: 'row', outcomeOf: doneOf(() => t('keys.escrowBox.confirmedTitle'), () => t('keys.escrowBox.confirmedNow', { key: shortId })) };
      confirmDocument = null;
      fileName = null;
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error);
      result = { at: 'row', outcomeOf: issues.length > 0 ? failedOf(() => t('keys.escrowBox.notConfirmed'), () => t('result.fixFields')) : errorOutcome(() => t('keys.escrowBox.notConfirmed'), error, t) };
    } finally {
      passphrase = '';
      busy = null;
    }
  }

  async function exportCopy(): Promise<void> {
    if (key === null) {
      return;
    }
    issues = validatePassphrase(exportPassphrase, exportAgain, t).map((issue) => ({ ...issue, field: issue.field === 'passphrase' ? 'exportPassphrase' : 'exportAgain' }));
    failure = null;
    result = null;
    if (issues.length > 0) {
      await tick();
      document.getElementById(issueFor(issues, 'exportPassphrase') !== null ? 'k-pp' : 'k-pp2')?.focus();
      return;
    }
    busy = 'export';
    const shortId = tinyKeyId(key.id);
    try {
      const text = (await api.post<string>(`/keys/${encodeURIComponent(key.id)}/escrow`, { passphrase: exportPassphrase }, { text: true })).data;
      exported = { keyId: key.id, document: text };
      const file = `laganor-key-${key.id.replaceAll('-', '')}.json`;
      saveText(file, text);
      result = { at: 'row', outcomeOf: doneOf(() => t('keys.escrowBox.exportedTitle'), () => t('keys.escrowBox.exportedNow', { key: shortId, file })) };
      exportPassphrase = '';
      exportAgain = '';
      page.panel = null;
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error, { passphrase: 'exportPassphrase' });
      result = { at: 'export', outcomeOf: issues.length > 0 ? failedOf(() => t('keys.escrowBox.notExported'), () => t('result.fixFields')) : errorOutcome(() => t('keys.escrowBox.notExported'), error, t) };
    } finally {
      busy = null;
    }
  }

  async function print(): Promise<void> {
    printedUtc = new Date();
    printing = true;
    await tick();
    window.print();
  }

  function setMonths(value: number): void {
    void page.saveSettings({ escrowReconfirmMonths: value }, 'escrow', () => i18n.plural('keys.escrowBox.savedMonths', value));
  }
</script>

<svelte:window onafterprint={() => (printing = false)} />

<section class="box" id="k-escrow" aria-label={t('key.escrow')}>
  <h2>{t('key.escrow')}<span>{key === null ? '' : key.state === 'active' ? t('keys.escrowBox.ofActive') : t('keys.escrowBox.ofKey', { key: tinyKeyId(key.id) })}</span></h2>
  <dl class="terms">
    <dt>{t('keys.escrowBox.step1')}</dt><dd>{t('keys.escrowBox.step1Text')}</dd>
    <dt>{t('keys.escrowBox.step2')}</dt><dd>{t('keys.escrowBox.step2Text')}</dd>
    <dt>{t('keys.escrowBox.step3')}</dt><dd>{t('keys.escrowBox.step3Text')}</dd>
  </dl>
  {#if key !== null}
    <div class="f sep">
      <span>{t('keys.escrowBox.state')}</span>
      <span class="value">
        {#if key.escrow.confirmedUtc != null}
          <MonoText template={t('keys.escrowBox.lastConfirmed')} values={{ time: formatUtcMinute(key.escrow.confirmedUtc) }} />{key.escrow.confirmedBy ? `, ${key.escrow.confirmedBy}` : ''}
        {:else if key.escrow.exportedUtc != null}
          <span class="tx-warn"><MonoText template={t('keys.escrowBox.exportedNotConfirmed')} values={{ time: formatUtcMinute(key.escrow.exportedUtc) }} /></span>
        {:else}
          <span class="tx-warn">{t('keys.escrowBox.neverExported')}</span>
        {/if}
      </span>
      <label for="k-file">{t('keys.escrowBox.file')}</label>
      <div class="stack">
        <input bind:this={fileInput} class="sr-only" type="file" tabindex="-1" accept=".json,application/json" aria-hidden="true" onchange={(event) => void chooseFile(event)} />
        <div class="row"><div class="tb"><button bind:this={chooseButton} id="k-file" type="button" disabled={busy !== null} aria-describedby="k-file-state" onclick={() => fileInput?.click()}>{t('keys.escrowBox.choose')}</button></div><span class={['hint inline', { mono: fileName !== null }]} id="k-file-state">{fileName ?? t('keys.escrowBox.noneChosen')}</span></div>
        {#if issueFor(issues, 'document') !== null}<span class="error-line">{issueFor(issues, 'document')}</span>{/if}
      </div>
      <label for="k-pass">{t('keys.escrowBox.passphrase')}</label>
      <div class="stack">
        <input id="k-pass" type="password" class="narrow" autocomplete="off" bind:value={passphrase} disabled={busy !== null} aria-invalid={issueFor(issues, 'passphrase') !== null} />
        {#if issueFor(issues, 'passphrase') !== null}<span class="error-line">{issueFor(issues, 'passphrase')}</span>{:else}<span class="hint">{t('keys.escrowBox.passphraseHint')}</span>{/if}
      </div>
    </div>
    {#if page.panel === 'export'}
      <div class="sep" role="group" aria-labelledby="k-export-title">
        <p class="msg"><strong class="value" id="k-export-title">{t('keys.escrowBox.exportTitle', { key: tinyKeyId(key.id) })}</strong><span class="sub block">{t('keys.escrowBox.exportIntro')}</span></p>
        <div class="f">
          <label for="k-pp">{t('keys.escrowBox.newPassphrase')}</label>
          <div class="stack">
            <input id="k-pp" type="password" class="narrow" autocomplete="new-password" bind:value={exportPassphrase} disabled={busy !== null} aria-invalid={issueFor(issues, 'exportPassphrase') !== null} />
            {#if issueFor(issues, 'exportPassphrase') !== null}<span class="error-line">{issueFor(issues, 'exportPassphrase')}</span>{:else}<span class="hint">{t('keys.escrowBox.newPassphraseHint')}</span>{/if}
          </div>
          <label for="k-pp2">{t('keys.escrowBox.passphraseAgain')}</label>
          <div class="stack">
            <input id="k-pp2" type="password" class="narrow" autocomplete="new-password" bind:value={exportAgain} disabled={busy !== null} aria-invalid={issueFor(issues, 'exportAgain') !== null} />
            {#if issueFor(issues, 'exportAgain') !== null}<span class="error-line">{issueFor(issues, 'exportAgain')}</span>{/if}
          </div>
          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy !== null || exportPassphrase === ''} onclick={() => void exportCopy()}>{busy === 'export' ? t('keys.escrowBox.exporting') : t('keys.escrowBox.exportButton')}</button>
            <button type="button" disabled={busy !== null} onclick={() => { page.panel = null; exportPassphrase = ''; exportAgain = ''; issues = []; result = null; }}>{t('keys.escrowBox.exportCancel')}</button>
          </div>
        </div>
        {#if result?.at === 'export'}<ActionResult {outcome} tasks={false} />{/if}
      </div>
    {/if}
  {/if}
  <div class="swl sep">
    <label>
      <span class="stack">
        <span>{i18n.plural('keys.escrowBox.reconfirm', months)}</span>
        <span class="hint">{settings?.escrowReconfirm && key?.escrow.confirmationDueUtc ? t('keys.escrowBox.reconfirmDue', { date: formatUtcDay(key.escrow.confirmationDueUtc) }) : t('keys.escrowBox.reconfirmHint')}</span>
      </span>
      <input type="checkbox" role="switch" class="sw" checked={settings?.escrowReconfirm ?? false} disabled={settings === null || page.saving} onchange={(event) => { const on = event.currentTarget.checked; void page.saveSettings({ escrowReconfirm: on }, 'escrow', () => t(on ? 'keys.escrowBox.reconfirmOn' : 'keys.escrowBox.reconfirmOff')); }} />
    </label>
    {#if settings?.escrowReconfirm}
      <div class="f subrow">
        <label for="k-months">{t('keys.escrowBox.every')}</label>
        <select id="k-months" class="fit" value={months} disabled={page.saving} onchange={(event) => setMonths(Number(event.currentTarget.value))}>
          {#each withCurrent(reconfirmChoices, months) as choice (choice)}<option value={choice}>{i18n.plural('keys.months', choice)}</option>{/each}
        </select>
      </div>
    {/if}
    <label>
      <span class="stack">
        <span>{t('keys.escrowBox.warning')}</span>
        <span class="hint">{t('keys.escrowBox.warningHint')}</span>
      </span>
      <input type="checkbox" role="switch" class="sw" checked={settings?.escrowWarning ?? true} disabled={settings === null || page.saving} onchange={(event) => { const on = event.currentTarget.checked; void page.saveSettings({ escrowWarning: on }, 'escrow', () => t(on ? 'keys.escrowBox.warningOn' : 'keys.escrowBox.warningOff')); }} />
    </label>
  </div>
  <ActionResult outcome={settingsOutcome} tasks={false} />
  {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
  <div class="status-panel">
    <div class="tb">
      <button type="button" class="pri" disabled={busy !== null || key === null} onclick={() => void confirm()}>{busy === 'confirm' ? t('keys.escrowBox.confirming') : t('keys.escrowBox.confirm')}</button>
      <button type="button" disabled={busy !== null || key === null} aria-expanded={page.panel === 'export'} onclick={() => { page.panel = 'export'; result = null; void tick().then(() => document.getElementById('k-pp')?.focus()); }}>{t('keys.escrowBox.exportNew')}</button>
      <button type="button" disabled={exported === null} aria-describedby="k-print-hint" onclick={() => void print()}>{t('keys.escrowBox.print')}</button>
    </div>
    <span class="hint" id="k-print-hint">{exported === null ? t('keys.escrowBox.printHint') : t('keys.escrowBox.printReady')}</span>
  </div>
  {#if result?.at === 'row'}<ActionResult {outcome} tasks={false} />{/if}
</section>

{#if printing && exported !== null && key !== null}
  <RecoverySheet document={exported.document} keyId={exported.keyId} createdUtc={key.createdUtc} {hostName} product={`Laganor ${data.system.data === null ? '' : displayVersion(data.system.data.version)}`} {printedUtc} />
{/if}
