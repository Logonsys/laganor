<script lang="ts">
  import type { StorageKind } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import { identifierProblem } from '../../lib/sourceForm';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';
  import { deriveTargetIdentifier } from '../../lib/targetForm';

  interface Props {
    target: TargetDraftState;
    kinds: readonly StorageKind[];
    existing: readonly string[];
    locked?: boolean;
  }

  let { target, kinds, existing, locked = false }: Props = $props();

  const form = $derived(target.form);
  const shownId = $derived(form.identifierEdited ? form.identifier : form.name.trim() === '' ? '' : deriveTargetIdentifier(form.name, existing));
  const problem = $derived(form.identifierEdited ? identifierProblem(form.identifier.trim(), existing) : null);
  const idIssue = $derived(issueFor(target.issues, 'identifier') ?? (problem === null ? null : t(`addSource.engine.id.${problem}`)));
  const nameIssue = $derived(issueFor(target.issues, 'name'));

  function chooseKind(value: string): void {
    const kind = kinds.find((item) => item.kind === value);
    if (kind !== undefined) {
      target.chooseKind(kind);
    }
  }

  function setIdentifier(value: string): void {
    target.form = value.trim() === '' ? { ...target.form, identifier: '', identifierEdited: false } : { ...target.form, identifier: value, identifierEdited: true };
  }
</script>

<section class="box wide" aria-label={t('addTarget.kind.label')}>
  <h2>{t('addTarget.kind.title')}</h2>
  {#if kinds.length === 0}
    <p class="msg">{t('addTarget.kind.none')}</p>
  {:else}
    <div class="kind-tiles" role="radiogroup" aria-label={t('addTarget.kind.kind')}>
      {#each kinds as kind (kind.kind)}
        {const selected = $derived(form.kind === kind.kind)}
        <label class={['kind-tile', { selected, off: locked && !selected }]}>
          <input class="sr-only" type="radio" name="t-kind" value={kind.kind} checked={selected} disabled={locked && !selected} onchange={() => chooseKind(kind.kind)} />
          <span class="kind-name">{kind.description.displayName}</span>
          {#if kind.description.summary != null}<span class="kind-summary">{kind.description.summary}</span>{/if}
        </label>
      {/each}
    </div>
    {#if locked}<p class="hint kind-fixed">{t('editTarget.kindFixed')}</p>{/if}
  {/if}
  <div class="f">
    <label for="t-name">{t('addTarget.kind.name')}</label>
    <input id="t-name" type="text" class="narrow" autocomplete="off" value={form.name} aria-invalid={nameIssue !== null} oninput={(event) => (target.form = { ...target.form, name: event.currentTarget.value })} />
    {#if nameIssue !== null}<p class="error">{nameIssue}</p>{/if}
    <label for="t-id">{t('addTarget.kind.identifier')}</label>
    <div class="stack">
      <input id="t-id" type="text" class="mono idfield" autocomplete="off" spellcheck="false" value={shownId} readonly={locked} aria-invalid={idIssue !== null} aria-describedby="t-id-hint" oninput={(event) => setIdentifier(event.currentTarget.value)} />
      <span class="hint" id="t-id-hint">{locked ? t('editTarget.identifierFixed') : t('addTarget.kind.fixed')}</span>
    </div>
    {#if idIssue !== null}<p class="error">{idIssue}</p>{/if}
  </div>
</section>
