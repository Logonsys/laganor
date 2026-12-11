<script lang="ts">
  import type { StorageField } from '../../lib/api/types';
  import { readFileText } from '../../lib/download';
  import { t } from '../../lib/i18n.svelte';
  import { choiceOf, type SecretChoice as SecretChoiceValue } from '../../lib/secretSources';
  import { issueFor } from '../../lib/setup';
  import { hostKeySetting, type TargetDraftState } from '../../lib/targetDraft.svelte';
  import { connectionKey, type FieldValue } from '../../lib/targetForm';
  import Segmented from '../Segmented.svelte';
  import SecretChoice from '../secrets/SecretChoice.svelte';

  interface Props {
    target: TargetDraftState;
    field: StorageField;
  }

  let { target, field }: Props = $props();

  const noChoice: SecretChoiceValue = choiceOf(null);
  const keyFileLimit = 64 * 1024;
  const id = $derived(`t-f-${field.name}`);
  const form = $derived(target.form);
  const problem = $derived(issueFor(target.issues, field.name) ?? (target.test !== null || target.draft?.checks != null ? target.diagnosticFor(field.name) : null));
  const referenceIssue = $derived(issueFor(target.issues, `secretReferences.${field.name}`));
  const pinned = $derived(typeof form.values[hostKeySetting] === 'string' ? (form.values[hostKeySetting] as string) : '');
  const reference = $derived(target.draft?.secrets.find((secret) => secret.name === field.name)?.reference ?? null);
  let fileProblem = $state<string | null>(null);

  function update(value: FieldValue): void {
    const before = connectionKey(target.form);
    target.form = { ...target.form, values: { ...target.form.values, [field.name]: value } };
    if (connectionKey(target.form) !== before) {
      target.resetConnectionResults();
    }
  }

  function updateChoice(choice: SecretChoiceValue): void {
    target.form = { ...target.form, choices: { ...target.form.choices, [field.name]: choice } };
    target.resetConnectionResults();
  }

  function updateSecret(value: string): void {
    target.form = { ...target.form, secrets: { ...target.form.secrets, [field.name]: value } };
    target.resetConnectionResults();
  }

  function text(): string {
    const value = form.values[field.name];
    return typeof value === 'string' ? value : '';
  }

  async function chooseKeyFile(event: Event): Promise<void> {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    fileProblem = null;
    if (file === undefined) {
      return;
    }
    try {
      updateSecret(await readFileText(file, keyFileLimit));
    } catch {
      fileProblem = t('addTarget.connection.keyFileTooLarge');
    }
  }
</script>

{#if field.kind === 'choice' && field.choices.length <= 3}
  <span id="{id}-label">{field.label}</span>
  <Segmented fill name={id} label={field.label} options={field.choices.map((choice) => ({ value: choice.value, label: choice.label }))} value={text()} onchange={(value: string) => update(value)} />
{:else if field.secret}
  <SecretChoice
    {id}
    label={field.label}
    choice={target.form.choices[field.name] ?? noChoice}
    issues={target.issues}
    prefix="secretReferences.{field.name}"
    storedHint={reference != null && (target.form.choices[field.name] ?? noChoice).mode === 'stored' ? t('secretChoice.replaceReference') : null}
    onchange={(choice) => updateChoice(choice)}>
    {#snippet stored()}
      {#if field.kind === 'secret-text'}
        <textarea {id} class="mono keytext" rows="4" spellcheck="false" autocomplete="off" value={target.form.secrets[field.name] ?? ''} placeholder={target.secretStored(field.name) && reference == null ? t('addTarget.connection.secretStored') : ''} aria-invalid={problem !== null || referenceIssue !== null} oninput={(event) => updateSecret(event.currentTarget.value)}></textarea>
        <input id="{id}-file" class="sr-only" type="file" tabindex="-1" aria-hidden="true" accept=".json,.pem,.key,.txt,application/json,text/plain" onchange={(event) => void chooseKeyFile(event)} />
        <span class="row">
          <button type="button" onclick={() => document.getElementById(`${id}-file`)?.click()}>{t('addTarget.connection.keyFile')}</button>
          {#if fileProblem !== null}<span class="error-line">{fileProblem}</span>{/if}
        </span>
      {:else}
        <input {id} type="password" autocomplete="new-password" value={target.form.secrets[field.name] ?? ''} placeholder={target.secretStored(field.name) && reference == null ? t('addTarget.connection.secretStored') : ''} aria-invalid={problem !== null || referenceIssue !== null} oninput={(event) => updateSecret(event.currentTarget.value)} />
      {/if}
      {#if referenceIssue !== null}<span class="error-line">{referenceIssue}</span>{:else}<span class="hint">{t('addTarget.connection.secretHint')}</span>{/if}
      {#if field.hint}<span class="hint">{field.hint}</span>{/if}
    {/snippet}
  </SecretChoice>
{:else}
  <label for={id}>{field.label}</label>
  <div class="stack">
    {#if field.kind === 'choice'}
      <select {id} value={text()} onchange={(event) => update(event.currentTarget.value)}>
        {#each field.choices as choice (choice.value)}<option value={choice.value}>{choice.label}</option>{/each}
      </select>
    {:else if field.kind === 'host-key'}
      {#if pinned !== ''}
        <span class="mono value path">{pinned}</span><span class="hint">{t('addTarget.connection.hostKeyPinned')}</span>
      {:else}
        <span class="hint">{t('addTarget.connection.hostKeyNotPinned')}</span>
      {/if}
    {:else}
      <input {id} type="text" class:mono={field.monospace} class:port={field.kind === 'number'} inputmode={field.kind === 'number' ? 'numeric' : undefined} autocomplete="off" spellcheck="false" value={text()} aria-invalid={problem !== null} oninput={(event) => update(event.currentTarget.value)} />
    {/if}
    {#if field.hint}<span class="hint">{field.hint}</span>{/if}
  </div>
{/if}
{#if problem !== null}<p class="error">{problem}</p>{/if}
