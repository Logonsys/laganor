<script lang="ts">
  import type { Snippet } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { SecretProbe } from '../../lib/api/types';
  import { findShell } from '../../lib/context';
  import { describeError } from '../../lib/errors';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SecretChoice, SecretMode } from '../../lib/secretSources';
  import { issueFor, type FieldIssue } from '../../lib/setup';
  import Segmented from '../Segmented.svelte';
  import ReadResult from './ReadResult.svelte';

  interface Props {
    id: string;
    label: string;
    choice: SecretChoice;
    issues: readonly FieldIssue[];
    prefix: string;
    disabled?: boolean;
    storedHint?: string | null;
    stored: Snippet;
    onchange: (choice: SecretChoice) => void;
  }

  let { id, label, choice, issues, prefix, disabled = false, storedHint = null, stored, onchange }: Props = $props();

  const data = findShell();
  const sources = $derived([...(data?.secretSources.data ?? [])].filter((source) => source.enabled || source.id === choice.sourceId).sort((a, b) => a.name.localeCompare(b.name)));
  const offered = $derived(sources.length > 0 || choice.mode === 'external');
  const selected = $derived(sources.find((source) => source.id === choice.sourceId) ?? null);
  const modeOptions = $derived<{ value: SecretMode; label: string }[]>([
    { value: 'stored', label: t('secretChoice.stored') },
    { value: 'external', label: t('secretChoice.external') }
  ]);
  let probing = $state(false);
  let probe = $state<SecretProbe | null>(null);
  let probeFailure = $state<string | null>(null);

  function set(change: Partial<SecretChoice>): void {
    probe = null;
    probeFailure = null;
    const next = { ...choice, ...change };
    if (next.mode === 'external' && next.sourceId === '' && sources.length === 1) {
      next.sourceId = sources[0]?.id ?? '';
    }
    onchange(next);
  }

  async function read(): Promise<void> {
    probe = null;
    probeFailure = null;
    if (choice.sourceId === '' || choice.path.trim() === '') {
      probeFailure = t(choice.sourceId === '' ? 'secretChoice.sourceRequired' : 'secretChoice.pathRequired');
      return;
    }
    probing = true;
    try {
      probe = (
        await api.post<SecretProbe>('/secret-sources/probe', {
          sourceId: choice.sourceId,
          path: choice.path.trim(),
          field: choice.field.trim() === '' ? null : choice.field.trim()
        })
      ).data;
    } catch (error) {
      probeFailure = describeError(error, t).title;
    } finally {
      probing = false;
    }
  }

  function issue(field: string): string | null {
    return issueFor(issues, `${prefix}.${field}`) ?? (field === 'path' ? issueFor(issues, prefix) : null);
  }
</script>

{#if choice.mode === 'external'}
  <span id="{id}-label">{label}</span>
{:else}
  <label for={id}>{label}</label>
{/if}
<div class="stack">
  {#if offered}
    <Segmented name="{id}-mode" label={t('secretChoice.mode', { label })} options={modeOptions} value={choice.mode} {disabled} onchange={(mode) => set({ mode })} />
  {/if}
  {#if choice.mode === 'stored'}
    {@render stored()}
    {#if storedHint !== null}<span class="hint">{storedHint}</span>{/if}
  {:else}
    <select id="{id}-source" class="narrow" aria-label={t('secretChoice.source')} value={choice.sourceId} {disabled} aria-invalid={issue('sourceId') !== null} onchange={(event) => set({ sourceId: event.currentTarget.value })}>
      <option value="" disabled>{t('secretChoice.pickSource')}</option>
      {#each sources as source (source.id)}
        <option value={source.id}>{source.name}</option>
      {/each}
    </select>
    {#if issue('sourceId') !== null}<span class="error-line">{issue('sourceId')}</span>{/if}
    <div class="row reading">
      <input id="{id}-path" type="text" class="mono grow" autocomplete="off" spellcheck="false" aria-label={t('secretChoice.path')} placeholder={selected === null ? t('secretChoice.path') : t(`secretSources.pathExample.${selected.kind}`)} value={choice.path} {disabled} aria-invalid={issue('path') !== null} oninput={(event) => set({ path: event.currentTarget.value })} />
      <input id="{id}-field" type="text" class="mono addr" autocomplete="off" spellcheck="false" aria-label={t('secretChoice.field')} placeholder={t('secretChoice.field')} value={choice.field} {disabled} aria-invalid={issue('field') !== null} oninput={(event) => set({ field: event.currentTarget.value })} />
      <button type="button" disabled={disabled || probing} onclick={() => void read()}>{probing ? t('secretSources.probe.reading') : t('secretSources.probe.read')}</button>
    </div>
    {#if issue('path') !== null}
      <span class="error-line">{issue('path')}</span>
    {:else if issue('field') !== null}
      <span class="error-line">{issue('field')}</span>
    {:else}
      <ReadResult {probe} failure={probeFailure} reading={probing} hint={t('secretChoice.hint')} />
    {/if}
  {/if}
</div>
