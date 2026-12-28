<script lang="ts">
  import { tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import { describeError } from '../../lib/errors';
  import { readFileText } from '../../lib/download';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';
  import Segmented from '../Segmented.svelte';

  interface Props {
    wizard: WizardState;
  }

  let { wizard }: Props = $props();

  type Choice = 'create' | 'import';

  let choice = $state<Choice>('create');
  let document = $state<string | null>(null);
  let fileName = $state<string | null>(null);
  let passphrase = $state('');
  let busy = $state(false);
  let failure = $state<string | null>(null);
  let issues = $state<FieldIssue[]>([]);
  let fileInput = $state<HTMLInputElement | null>(null);
  let chooseButton = $state<HTMLButtonElement | null>(null);

  const enabled = $derived(wizard.progress !== null);
  const boxState = $derived(wizard.stepState(4));
  const keyId = $derived(wizard.progress?.keyId ?? null);
  const done = $derived(keyId !== null);
  const shownChoice = $derived<Choice>(done ? (wizard.progress?.keyOrigin === 'imported' ? 'import' : 'create') : choice);
  const protector = $derived(wizard.system?.vault.protector ?? null);
  const keptIn = $derived(
    protector === null ? '' : ['dpapi', 'keyfile', 'env', 'systemd'].includes(protector) ? t(`wizard.key.kept.${protector}`) : t('wizard.key.kept.other', { protector })
  );

  const choices = $derived<{ value: Choice; label: string }[]>([
    { value: 'create', label: t('wizard.key.create') },
    { value: 'import', label: t('wizard.key.import') }
  ]);

  async function create(): Promise<void> {
    busy = true;
    failure = null;
    try {
      await api.post('/keys/rotate');
      await wizard.refresh();
    } catch (error) {
      failure = describeError(error, t).title;
    } finally {
      busy = false;
    }
  }

  async function chooseFile(event: Event & { currentTarget: HTMLInputElement }): Promise<void> {
    const input = event.currentTarget;
    const file = input.files?.[0];
    document = null;
    fileName = null;
    if (file === undefined) {
      return;
    }
    try {
      document = await readFileText(file);
      fileName = file.name;
    } catch (error) {
      failure = describeError(error, t).title;
    }
    input.value = '';
  }

  async function importKey(): Promise<void> {
    issues = [];
    failure = null;
    if (document === null) {
      issues = [{ field: 'document', text: t('wizard.escrow.fileRequired') }];
      chooseButton?.focus();
      return;
    }
    busy = true;
    try {
      await api.post('/keys/import', { document, passphrase, activate: true });
      passphrase = '';
      document = null;
      await wizard.refresh();
    } catch (error) {
      issues = issuesFromError(error);
      failure = issues.length > 0 ? null : describeError(error, t).title;
      await tick();
      (issueFor(issues, 'document') !== null ? chooseButton : window.document.getElementById('w-key-pp'))?.focus();
    } finally {
      busy = false;
    }
  }
</script>

<section class="box" id="step-4" aria-label={t('wizard.key.label')}>
  <h2>{t('wizard.key.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <div class="f">
    <span id="w-key">{t('wizard.key.key')}</span>
    <div class="stack">
      <fieldset class="plain" disabled={!enabled || done || busy}>
        <Segmented fill name="w-key-choice" label={t('wizard.key.key')} options={choices} value={shownChoice} onchange={(value) => (choice = value)} />
      </fieldset>
      {#if !enabled}<span class="hint">{t('wizard.time.afterAdmin')}</span>{/if}
    </div>
    {#if !done && shownChoice === 'import'}
      <span>{t('wizard.key.file')}</span>
      <div class="stack">
        <input bind:this={fileInput} id="w-key-file" class="sr-only" type="file" tabindex="-1" accept=".json,application/json" onchange={(event) => void chooseFile(event)} aria-hidden="true" />
        <div class="tb"><button bind:this={chooseButton} type="button" disabled={!enabled || busy} onclick={() => fileInput?.click()} aria-describedby="w-key-file-name">{t('wizard.key.chooseFile')}</button></div>
        <span class="hint mono" id="w-key-file-name">{fileName ?? t('wizard.key.noFile')}</span>
      </div>
      {#if issueFor(issues, 'document') !== null}<p class="error">{issueFor(issues, 'document')}</p>{/if}
      <label for="w-key-pp">{t('wizard.key.passphrase')}</label>
      <input id="w-key-pp" type="password" autocomplete="off" bind:value={passphrase} disabled={!enabled || busy} aria-invalid={issueFor(issues, 'passphrase') !== null} />
      {#if issueFor(issues, 'passphrase') !== null}<p class="error">{issueFor(issues, 'passphrase')}</p>{/if}
    {/if}
    <span>{t('wizard.key.id')}</span>
    <span class={['value', { mono: keyId !== null }]}>{keyId ?? t('wizard.key.none')}</span>
    <span>{t('wizard.key.keptIn')}</span>
    <span class="value">{keptIn}</span>
  </div>
  {#if enabled && !done}
    <div class="status-panel">
      {#if failure !== null}<p class="msg err" role="alert">{failure}</p>{/if}
      <div class="tb">
        {#if shownChoice === 'create'}
          <button type="button" class="pri" disabled={busy} onclick={() => void create()}>{t('wizard.key.createButton')}</button>
        {:else}
          <button type="button" class="pri" disabled={busy || passphrase === ''} onclick={() => void importKey()}>{t('wizard.key.importButton')}</button>
        {/if}
      </div>
    </div>
  {/if}
  <p class="msg sep">{t('wizard.key.text')}</p>
</section>
