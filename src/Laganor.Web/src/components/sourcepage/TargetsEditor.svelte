<script lang="ts">
  import { untrack } from 'svelte';
  import Segmented from '../Segmented.svelte';
  import { api } from '../../lib/app.svelte';
  import type { Source } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { t } from '../../lib/i18n.svelte';
  import { storageKindName } from '../../lib/names';
  import type { SourcePageState } from '../../lib/sourcePage.svelte';
  import { targetChoiceProblem, type TargetScope } from '../../lib/targetChoice';

  interface Props {
    page: SourcePageState;
    source: Source;
    onclose: () => void;
    onsaved: (outcomeOf: OutcomeOf) => void;
  }

  let { page, source, onclose, onsaved }: Props = $props();

  const data = useShell();
  const targets = $derived(data.targets.data ?? []);
  let scope = $state<TargetScope>(untrack(() => (source.storageTargets.length === 0 ? 'all' : 'picked')));
  let picked = $state<string[]>(untrack(() => [...source.storageTargets]));
  let saving = $state(false);
  let failureOf = $state<OutcomeOf | null>(null);
  const failure = $derived(failureOf === null ? null : failureOf());
  const problem = $derived(targetChoiceProblem(scope, picked, targets));
  const scopes = $derived<{ value: TargetScope; label: string }[]>([
    { value: 'all', label: t('targets.scope.all') },
    { value: 'picked', label: t('targets.scope.picked') }
  ]);

  function toggle(id: string, on: boolean): void {
    picked = on ? [...picked.filter((item) => item !== id), id] : picked.filter((item) => item !== id);
  }

  async function save(): Promise<void> {
    if (problem !== null) {
      return;
    }
    saving = true;
    failureOf = null;
    try {
      const ordered = targets.map((target) => target.id).filter((id) => picked.includes(id));
      const all = scope === 'all';
      const names = targets.filter((target) => ordered.includes(target.id)).map((target) => target.name).join(', ');
      await api.put<Source>(`/sources/${encodeURIComponent(source.id)}`, { storageTargets: all ? [] : ordered }, { ifMatch: source.version });
      await Promise.all([page.loadSource(), page.loadProtection(), data.loadInventory()]);
      onsaved(doneOf(() => t('result.saved'), () => (all ? t('targets.savedAll') : t('targets.savedPicked', { targets: names }))));
    } catch (error) {
      failureOf = errorOutcome(() => t('result.notSaved'), error, t);
    } finally {
      saving = false;
    }
  }
</script>

<div class="editor sep" role="group" aria-labelledby="tg-title">
  <p class="msg strong" id="tg-title">{t('targets.title')}</p>
  <div class="f">
    <span id="tg-scope">{t('targets.scope')}</span>
    <div class="stack">
      <Segmented fill name="tg-scope" label={t('targets.scope')} options={scopes} value={scope} onchange={(next) => (scope = next)} />
      <span class="hint">{scope === 'all' ? t('targets.scope.allHint') : t('targets.scope.pickedHint')}</span>
    </div>
  </div>
  {#if targets.length === 0}
    <p class="msg">{t('protection.noTargets')}</p>
  {:else if scope === 'picked'}
    <div class="swl">
      {#each targets as target (target.id)}
        <label>
          <span class="stack"><span>{target.name}</span><span class="hint">{storageKindName(target.kind, data.storageKinds.data)}{target.enabled ? '' : `, ${t('tone.disabled').toLowerCase()}`}</span></span>
          <input type="checkbox" role="switch" class="sw" checked={picked.includes(target.id)} onchange={(event) => toggle(target.id, event.currentTarget.checked)} />
        </label>
      {/each}
    </div>
  {/if}
  {#if problem !== null}<p class="msg warn" role="alert">{t(problem)}</p>{/if}
  <div class="tb pad">
    <button type="button" class="pri" disabled={saving || problem !== null} onclick={() => void save()}>{saving ? t('busy.saving') : t('targets.save')}</button>
    <button type="button" disabled={saving} onclick={onclose}>{t('targets.cancel')}</button>
  </div>
  <ActionResult outcome={failure} tasks={false} />
</div>
