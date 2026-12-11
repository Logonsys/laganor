<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import { readFileText } from '../../lib/download';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';

  interface Props {
    keys: string[];
    disabled: boolean;
    onimported: (outcomeOf: OutcomeOf) => void;
  }

  let { keys, disabled, onimported }: Props = $props();

  let open = $state(false);
  let document = $state<string | null>(null);
  let fileName = $state<string | null>(null);
  let passphrase = $state('');
  let busy = $state(false);
  let failureOf = $state<OutcomeOf | null>(null);
  const failure = $derived(failureOf === null ? null : failureOf());
  let issues = $state<FieldIssue[]>([]);
  let fileInput = $state<HTMLInputElement | null>(null);

  async function choose(event: Event): Promise<void> {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    failureOf = null;
    document = null;
    fileName = null;
    if (file !== undefined) {
      try {
        document = await readFileText(file);
        fileName = file.name;
      } catch (error) {
        failureOf = errorOutcome(() => t('keys.import.notRead'), error, t);
      }
    }
    input.value = '';
  }

  async function importKey(): Promise<void> {
    issues = [];
    failureOf = null;
    if (document === null) {
      issues = [{ field: 'document', text: t('restore.key.fileRequired') }];
      return;
    }
    busy = true;
    try {
      await api.post('/keys/import', { document, passphrase, activate: false });
      passphrase = '';
      document = null;
      fileName = null;
      open = false;
      const names = keys.join(', ');
      onimported(doneOf(() => t('result.imported'), () => t('restore.key.imported', { keys: names })));
    } catch (error) {
      issues = issuesFromError(error);
      failureOf = issues.length > 0 ? failedOf(() => t('result.notImported'), () => t('result.fixFields')) : errorOutcome(() => t('result.notImported'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

{#if !open}
  <span class="tb"><button type="button" {disabled} onclick={() => (open = true)}>{t('restore.key.import')}</button></span>
{:else}
  <div class="keyimport" role="group" aria-label={t('restore.key.importLabel', { keys: keys.join(', ') })}>
    <div class="f short">
      <span>{t('restore.key.file')}</span>
      <div class="stack">
        <input bind:this={fileInput} class="sr-only" type="file" tabindex="-1" accept=".json,application/json" aria-hidden="true" onchange={(event) => void choose(event)} />
        <span class="tb"><button type="button" disabled={busy || disabled} aria-describedby="r-key-file" onclick={() => fileInput?.click()}>{t('restore.key.chooseFile')}</button></span>
        <span class="hint mono" id="r-key-file">{fileName ?? t('restore.key.noFile')}</span>
        {#if issueFor(issues, 'document') !== null}<span class="error-line">{issueFor(issues, 'document')}</span>{/if}
      </div>
      <label for="r-key-pp">{t('restore.key.passphrase')}</label>
      <div class="stack">
        <input id="r-key-pp" type="password" class="narrow" autocomplete="off" bind:value={passphrase} disabled={busy || disabled} aria-invalid={issueFor(issues, 'passphrase') !== null} />
        {#if issueFor(issues, 'passphrase') !== null}<span class="error-line">{issueFor(issues, 'passphrase')}</span>{:else}<span class="hint">{t('restore.key.passphraseHint')}</span>{/if}
      </div>
    </div>
    <span class="tb">
      <button type="button" class="pri" disabled={busy || disabled || passphrase === ''} onclick={() => void importKey()}>{busy ? t('busy.importing') : t('restore.key.importButton')}</button>
      <button type="button" disabled={busy} onclick={() => { open = false; passphrase = ''; document = null; fileName = null; failureOf = null; }}>{t('restore.key.cancel')}</button>
    </span>
    <ActionResult outcome={failure} tasks={false} />
  </div>
{/if}
