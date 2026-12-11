<script lang="ts">
  import type { Engine } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import { deriveIdentifier, identifierProblem } from '../../lib/sourceForm';
  import Segmented from '../Segmented.svelte';

  interface Props {
    source: SourceDraftState;
    engines: readonly Engine[];
    existing: readonly string[];
    locked?: boolean;
  }

  let { source, engines, existing, locked = false }: Props = $props();

  const form = $derived(source.form);
  const shownId = $derived(form.identifierEdited ? form.identifier : form.name.trim() === '' ? '' : deriveIdentifier(form.name, existing));
  const problem = $derived(form.identifierEdited ? identifierProblem(form.identifier.trim(), existing) : null);
  const idIssue = $derived(issueFor(source.issues, 'identifier') ?? (problem === null ? null : t(`addSource.engine.id.${problem}`)));
  const options = $derived(engines.map((engine) => ({ value: engine.id, label: engine.displayName })));

  function chooseEngine(id: string): void {
    const engine = engines.find((item) => item.id === id);
    if (engine !== undefined) {
      source.chooseEngine(engine);
    }
  }

  function setIdentifier(value: string): void {
    source.form = value.trim() === '' ? { ...source.form, identifier: '', identifierEdited: false } : { ...source.form, identifier: value, identifierEdited: true };
  }
</script>

<section class="box wide" aria-label={t('addSource.engine.label')}>
  <h2>{t('addSource.engine.title')}</h2>
  <div class="f">
    <span id="s-eng">{t('addSource.engine.engine')}</span>
    {#if engines.length === 0}
      <span class="value">{t('addSource.engine.none')}</span>
    {:else if locked}
      <div class="stack">
        <span class="value">{options.find((option) => option.value === form.engine)?.label ?? form.engine}</span>
        <span class="hint">{t('editSource.engineFixed')}</span>
      </div>
    {:else}
      <Segmented fill name="s-eng" label={t('addSource.engine.engine')} {options} value={form.engine} onchange={chooseEngine} />
    {/if}
    <label for="s-name">{t('addSource.engine.name')}</label>
    <input id="s-name" type="text" class="narrow" autocomplete="off" value={form.name} aria-invalid={issueFor(source.issues, 'name') !== null} oninput={(event) => (source.form = { ...source.form, name: event.currentTarget.value })} />
    {#if issueFor(source.issues, 'name') !== null}<p class="error">{issueFor(source.issues, 'name')}</p>{/if}
    <label for="s-id">{t('addSource.engine.identifier')}</label>
    <div class="stack">
      <input id="s-id" type="text" class="mono idfield" autocomplete="off" spellcheck="false" value={shownId} readonly={locked} aria-invalid={idIssue !== null} aria-describedby="s-id-hint" oninput={(event) => setIdentifier(event.currentTarget.value)} />
      <span class="hint" id="s-id-hint">{locked ? t('editSource.identifierFixed') : t('addSource.engine.fixed')}</span>
    </div>
    {#if idIssue !== null}<p class="error">{idIssue}</p>{/if}
  </div>
</section>
