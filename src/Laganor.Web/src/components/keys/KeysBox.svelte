<script lang="ts">
  import { tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import { readFileText } from '../../lib/download';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import { flashOn } from '../../lib/flash.svelte';
  import ActionResult from '../ActionResult.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { deleteReason, escrowSentence, inUseText, neededSentence, shortKeyId, tinyKeyId } from '../../lib/keys';
  import type { KeysPageState } from '../../lib/keysPage.svelte';
  import { hrefFor, router } from '../../lib/router.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: KeysPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const summary = $derived(page.summary.data);
  const selected = $derived(page.selected);
  const blocked = $derived(selected === null ? null : deleteReason(selected, kit));

  let busy = $state(false);
  let failure = $state<{ at: 'import' | 'delete'; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(failure === null ? null : failure.outcomeOf());
  let importDocument = $state<string | null>(null);
  let importName = $state<string | null>(null);
  let importPassphrase = $state('');
  let importActivate = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let fileInput = $state<HTMLInputElement | null>(null);

  function select(id: string): void {
    router.navigate(hrefFor({ name: 'key', id }));
  }

  async function chooseFile(event: Event & { currentTarget: HTMLInputElement }): Promise<void> {
    const input = event.currentTarget;
    const file = input.files?.[0];
    importDocument = null;
    importName = null;
    failure = null;
    if (file !== undefined) {
      try {
        importDocument = await readFileText(file);
        importName = file.name;
        await tick();
        document.getElementById('k-import-pp')?.focus();
      } catch (error) {
        failure = { at: 'import', outcomeOf: errorOutcome(() => t('keys.import.notRead'), error, t) };
      }
    }
    input.value = '';
  }

  function closeImport(): void {
    page.panel = null;
    importDocument = null;
    importName = null;
    importPassphrase = '';
    importActivate = false;
    issues = [];
    failure = null;
  }

  async function importKey(): Promise<void> {
    issues = [];
    failure = null;
    if (importDocument === null) {
      issues = [{ field: 'document', text: t('keys.import.fileRequired') }];
      return;
    }
    busy = true;
    try {
      const created = (await api.post<{ id: string; state: string }>('/keys/import', { document: importDocument, passphrase: importPassphrase, activate: importActivate })).data;
      const key = shortKeyId(created.id);
      const active = created.state === 'active';
      closeImport();
      await onchanged();
      const href = hrefFor({ name: 'key', id: created.id });
      flashOn(href, doneOf(() => t('result.imported'), () => t(active ? 'keys.import.doneActive' : 'keys.import.doneRetired', { key })));
      router.navigate(href);
    } catch (error) {
      issues = issuesFromError(error);
      failure = { at: 'import', outcomeOf: issues.length > 0 ? failedOf(() => t('result.notImported'), () => t('result.fixFields')) : errorOutcome(() => t('result.notImported'), error, t) };
      importPassphrase = '';
    } finally {
      busy = false;
    }
  }

  async function remove(): Promise<void> {
    if (selected === null) {
      return;
    }
    busy = true;
    failure = null;
    const removed = selected.id;
    try {
      await api.delete(`/keys/${encodeURIComponent(removed)}`, { query: { confirmation: removed } });
      page.panel = null;
      const key = shortKeyId(removed);
      const href = hrefFor({ name: 'keys' });
      flashOn(href, doneOf(() => t('result.deleted'), () => t('keys.delete.done', { key })));
      router.navigate(href);
      await onchanged();
    } catch (error) {
      failure = { at: 'delete', outcomeOf: errorOutcome(() => t('result.notDeleted'), error, t) };
    } finally {
      busy = false;
    }
  }
</script>

<section class="box wide" aria-label={t('keys.table.title')}>
  <h2>{t('keys.table.title')}</h2>
  {#if summary === null}
    <StateMessage status={page.summary.status} error={page.summary.error} />
  {:else}
    {#if summary.keys.length === 0}
      <p class="msg">{t('keys.table.none')}</p>
    {:else}
      <table class="keys">
        <thead>
          <tr>
            <th scope="col">{t('key.id')}</th>
            <th scope="col">{t('keys.col.state')}</th>
            <th scope="col">{t('keys.col.inUse')}</th>
            <th scope="col" class="nh">{t('keys.col.backups')}</th>
            <th scope="col">{t('key.escrow')}</th>
            <th scope="col">{t('keys.col.needed')}</th>
          </tr>
        </thead>
        <tbody>
          {#each summary.keys as key (key.id)}
            {const escrow = $derived(escrowSentence(key, kit))}
            <tr class={{ sel: selected?.id === key.id }}>
              <th scope="row"><button type="button" class="linkish mono" aria-pressed={selected?.id === key.id} title={key.id} onclick={() => select(key.id)}>{shortKeyId(key.id)}</button></th>
              <td>{t(`key.state.${key.state}`)}</td>
              <td class="mono">{inUseText(key, kit)}</td>
              <td class="n">{i18n.number(key.artifacts)}</td>
              <td class={['wrap', { 'tx-warn': escrow.tone === 'warn' }]}>{escrow.text}</td>
              <td class="wrap">{neededSentence(key, kit)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
    <p class="msg sep">{t('keys.table.rule')}</p>
    {#if selected !== null && selected.state === 'retired'}
      <div class="status-panel">
        <div class="row">
          <div class="tb"><button type="button" disabled={!selected.deletable || busy} aria-describedby="k-delete-why" onclick={() => { page.panel = 'delete'; failure = null; }}>{t('keys.delete.button', { key: tinyKeyId(selected.id) })}</button></div>
          <span class="hint" id="k-delete-why">{blocked ?? t('keys.delete.allowed')}</span>
        </div>
      </div>
    {/if}
    {#if page.panel === 'delete' && selected !== null && selected.deletable}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="k-delete-title">
        <div class="stack">
          <strong id="k-delete-title">{t('keys.delete.question', { key: shortKeyId(selected.id) })}</strong>
          <span>{t('keys.delete.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={() => void remove()}>{busy ? t('busy.deleting') : t('keys.delete.confirm')}</button>
          <button type="button" disabled={busy} onclick={() => (page.panel = null)}>{t('keys.delete.keep')}</button>
        </div>
      </div>
      {#if failure?.at === 'delete'}<ActionResult {outcome} tasks={false} />{/if}
    {/if}
    {#if page.panel === 'import'}
      <div class="sep" role="group" aria-labelledby="k-import-title">
        <p class="msg"><strong class="value" id="k-import-title">{t('keys.import.title')}</strong><span class="sub block">{t('keys.import.intro')}</span></p>
        <div class="f">
          <span>{t('keys.import.file')}</span>
          <div class="stack">
            <input bind:this={fileInput} class="sr-only" type="file" tabindex="-1" accept=".json,application/json" aria-hidden="true" onchange={(event) => void chooseFile(event)} />
            <div class="tb"><button type="button" id="k-import-file" disabled={busy} aria-describedby="k-import-file-state" onclick={() => fileInput?.click()}>{t('keys.import.choose')}</button></div>
            <span class={['hint', { mono: importName !== null }]} id="k-import-file-state">{importName ?? t('keys.import.noFile')}</span>
            {#if issueFor(issues, 'document') !== null}<span class="error-line">{issueFor(issues, 'document')}</span>{/if}
          </div>
          <label for="k-import-pp">{t('keys.import.passphrase')}</label>
          <div class="stack">
            <input id="k-import-pp" type="password" class="narrow" autocomplete="off" bind:value={importPassphrase} disabled={busy} aria-invalid={issueFor(issues, 'passphrase') !== null} />
            {#if issueFor(issues, 'passphrase') !== null}<span class="error-line">{issueFor(issues, 'passphrase')}</span>{:else}<span class="hint">{t('keys.import.passphraseHint')}</span>{/if}
          </div>
          <span>{t('keys.import.activate')}</span>
          <div class="stack">
            <label class="opt"><input type="checkbox" role="switch" class="sw" bind:checked={importActivate} disabled={busy} aria-describedby="k-import-activate-hint" /><span class="sr-only">{t('keys.import.activate')}</span></label>
            <span class="hint" id="k-import-activate-hint">{importActivate ? t('keys.import.activeHint') : t('keys.import.retiredHint')}</span>
          </div>
          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy || importPassphrase === ''} onclick={() => void importKey()}>{busy ? t('busy.importing') : t('keys.import.button')}</button>
            <button type="button" disabled={busy} onclick={closeImport}>{t('keys.import.cancel')}</button>
          </div>
        </div>
        {#if failure?.at === 'import'}<ActionResult {outcome} tasks={false} />{/if}
      </div>
    {/if}
  {/if}
</section>
