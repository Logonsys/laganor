<script lang="ts">
  import { tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { SecretProbe, SecretSource, SecretSourceField, SecretSourceKind } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { describeError, errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, runningOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import {
    fieldVisible,
    newSourceForm,
    sourceFieldKey,
    sourceFormIssues,
    sourceFormOf,
    sourceLocation,
    sourceRequestOf,
    sourceSignIn,
    type SourceForm
  } from '../../lib/secretSources';
  import type { SecretSourcesPageState } from '../../lib/secretSourcesPage.svelte';
  import { firstIssueField, issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import Segmented from '../Segmented.svelte';
  import StateMessage from '../StateMessage.svelte';
  import ReadResult from './ReadResult.svelte';

  interface Props {
    page: SecretSourcesPageState;
    administrator: boolean;
    onchanged: () => Promise<void>;
  }

  let { page, administrator, onchanged }: Props = $props();

  const data = useShell();
  const options = $derived(page.options.data);
  const sources = $derived([...(data.secretSources.data ?? [])].sort((a, b) => a.name.localeCompare(b.name)));

  let form = $state<SourceForm | null>(null);
  let issues = $state<FieldIssue[]>([]);
  let busy = $state<'save' | 'delete' | 'switch' | null>(null);
  let removing = $state<SecretSource | null>(null);
  let result = $state<{ at: string; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(result === null ? null : result.outcomeOf());
  const formAt = 'form';
  const boxAt = 'box';
  let probePath = $state('');
  let probeField = $state('');
  let probing = $state(false);
  let probe = $state<SecretProbe | null>(null);
  let probeFailure = $state<string | null>(null);

  const editing = $derived(form?.id == null ? null : (sources.find((source) => source.id === form?.id) ?? null));
  const kind = $derived(form === null ? null : (options?.kinds.find((entry) => entry.kind === form?.kind) ?? null));
  const storedSecrets = $derived((editing?.secrets ?? []).filter((secret) => secret.set).map((secret) => secret.name));
  const kindOptions = $derived((options?.kinds ?? []).map((entry) => ({ value: entry.kind, label: kindName(entry.kind) })));
  const visible = $derived(kind === null || form === null ? [] : kind.fields.filter((field) => fieldVisible(field, form?.values ?? {}, kind)));
  const basic = $derived(visible.filter((field) => !field.advanced));
  const advanced = $derived(visible.filter((field) => field.advanced));

  $effect(() => {
    if (page.adding && form === null && options !== null) {
      const first = options.kinds[0];
      if (first !== undefined) {
        open(newSourceForm(first, options));
      }
    }
  });

  function kindName(value: string): string {
    return i18n.has(`secretSources.kind.${value}`) ? t(`secretSources.kind.${value}`) : value;
  }

  function fieldLabel(field: SecretSourceField): string {
    const key = `secretSources.field.${field.name}`;
    return i18n.has(key) ? t(key) : field.name;
  }

  function fieldHint(field: SecretSourceField): string | null {
    if (field.secret && storedSecrets.includes(field.name)) {
      return t('secretSources.form.secretStored');
    }
    const specific = `secretSources.hint.${form?.kind}.${field.name}`;
    if (i18n.has(specific)) {
      return t(specific);
    }
    const general = `secretSources.hint.${field.name}`;
    return i18n.has(general) ? t(general) : null;
  }

  function choiceText(sourceKind: string | undefined, fieldName: string, choice: string): string {
    const specific = `secretSources.choice.${sourceKind}.${fieldName}.${choice}`;
    if (i18n.has(specific)) {
      return t(specific);
    }
    const general = `secretSources.choice.${fieldName}.${choice}`;
    return i18n.has(general) ? t(general) : choice;
  }

  function choiceLabel(field: SecretSourceField, choice: string): string {
    return choiceText(form?.kind, field.name, choice);
  }

  function signInText(source: SecretSource): string {
    const auth = sourceSignIn(source, options?.kinds.find((entry) => entry.kind === source.kind));
    return auth === '' ? t('secretSources.signIn.none') : choiceText(source.kind, 'auth', auth);
  }

  function open(next: SourceForm): void {
    form = next;
    issues = [];
    result = null;
    removing = null;
    probe = null;
    probeFailure = null;
    probePath = '';
    probeField = '';
  }

  function close(): void {
    form = null;
    issues = [];
    probe = null;
    probeFailure = null;
    page.adding = false;
  }

  async function edit(source: SecretSource): Promise<void> {
    const sourceKind = options?.kinds.find((entry) => entry.kind === source.kind);
    if (sourceKind === undefined) {
      return;
    }
    page.adding = false;
    open(sourceFormOf(source, sourceKind));
    await tick();
    document.getElementById('s-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('s-name')?.focus();
  }

  function changeKind(value: string): void {
    const next = options?.kinds.find((entry) => entry.kind === value);
    if (form === null || options === null || next === undefined) {
      return;
    }
    form = { ...newSourceForm(next, options), name: form.name, refreshMinutes: form.refreshMinutes, maxStaleHours: form.maxStaleHours };
    issues = [];
    probe = null;
    probeFailure = null;
  }

  function inputId(field: string): string {
    return `s-${field.replace('.', '-')}`;
  }

  async function focusIssue(order: readonly string[]): Promise<void> {
    const field = firstIssueField(issues, order);
    if (field !== null) {
      await tick();
      const id = inputId(field);
      (document.getElementById(id) ?? document.querySelector<HTMLElement>(`input[name="${id}"]:checked`) ?? document.querySelector<HTMLElement>(`input[name="${id}"]`))?.focus();
    }
  }

  function order(kindEntry: SecretSourceKind): string[] {
    return ['name', ...kindEntry.fields.map(sourceFieldKey), 'refreshMinutes', 'maxStaleHours'];
  }

  async function save(): Promise<void> {
    if (form === null || kind === null || options === null) {
      return;
    }
    result = null;
    issues = sourceFormIssues(form, kind, storedSecrets, options, t);
    if (issues.length > 0) {
      await focusIssue(order(kind));
      return;
    }
    busy = 'save';
    const adding = editing === null;
    try {
      const body = sourceRequestOf(form, kind);
      const name = body.name ?? '';
      if (editing === null) {
        await api.post<SecretSource>('/secret-sources', body);
        result = { at: boxAt, outcomeOf: doneOf(() => t('result.added'), () => t('secretSources.done.added', { name })) };
      } else {
        await api.put<SecretSource>(`/secret-sources/${encodeURIComponent(editing.id)}`, body, { ifMatch: editing.version });
        result = { at: boxAt, outcomeOf: doneOf(() => t('result.saved'), () => t('secretSources.done.saved', { name })) };
      }
      close();
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error);
      const title = (): string => t(adding ? 'result.notAdded' : 'result.notSaved');
      result = { at: formAt, outcomeOf: issues.length > 0 ? failedOf(title, () => t('result.fixFields')) : errorOutcome(title, error, t) };
    } finally {
      busy = null;
    }
    if (issues.length > 0 && kind !== null) {
      await focusIssue(order(kind));
    }
  }

  async function read(): Promise<void> {
    if (form === null || kind === null) {
      return;
    }
    probe = null;
    probeFailure = null;
    if (probePath.trim() === '') {
      probeFailure = t('secretChoice.pathRequired');
      return;
    }
    probing = true;
    try {
      const body = sourceRequestOf(form, kind);
      probe = (
        await api.post<SecretProbe>('/secret-sources/probe', {
          sourceId: editing?.id ?? null,
          source: { ...body, id: editing?.id ?? null },
          path: probePath.trim(),
          field: probeField.trim() === '' ? null : probeField.trim()
        })
      ).data;
    } catch (error) {
      const found = issuesFromError(error);
      probeFailure = found.length > 0 ? found.map((issue) => issue.text).join(' ') : describeError(error, t).title;
    } finally {
      probing = false;
    }
  }

  async function setEnabled(source: SecretSource, on: boolean): Promise<void> {
    busy = 'switch';
    const name = source.name;
    result = { at: source.id, outcomeOf: runningOf(() => t('busy.saving')) };
    try {
      await api.put(`/secret-sources/${encodeURIComponent(source.id)}`, { enabled: on }, { ifMatch: source.version });
      result = { at: source.id, outcomeOf: doneOf(() => t(on ? 'result.switchedOn' : 'result.switchedOff'), () => t(on ? 'secretSources.done.on' : 'secretSources.done.off', { name })) };
    } catch (error) {
      result = { at: source.id, outcomeOf: errorOutcome(() => t('result.notChanged'), error, t) };
    } finally {
      await onchanged();
      busy = null;
    }
  }

  async function remove(): Promise<void> {
    const source = removing;
    if (source === null) {
      return;
    }
    busy = 'delete';
    const name = source.name;
    result = null;
    try {
      await api.delete(`/secret-sources/${encodeURIComponent(source.id)}`, { ifMatch: source.version });
      result = { at: boxAt, outcomeOf: doneOf(() => t('result.deleted'), () => t('secretSources.done.deleted', { name })) };
      removing = null;
      if (form?.id === source.id) {
        close();
      }
    } catch (error) {
      const found = issuesFromError(error);
      const text = found.map((issue) => issue.text).join(' ');
      result = { at: boxAt, outcomeOf: found.length > 0 ? failedOf(() => t('result.notDeleted'), () => text) : errorOutcome(() => t('result.notDeleted'), error, t) };
    } finally {
      await onchanged();
      busy = null;
    }
  }

</script>

{#snippet fieldRow(field: SecretSourceField)}
  {const key = $derived(sourceFieldKey(field))}
  {const id = $derived(inputId(key))}
  {const issue = $derived(issueFor(issues, key))}
  {const hint = $derived(fieldHint(field))}
  {#if form !== null}
    {#if field.kind === 'choice' || field.kind === 'switch'}
      <span>{fieldLabel(field)}</span>
    {:else}
      <label for={id}>{fieldLabel(field)}</label>
    {/if}
    <div class="stack">
      {#if field.kind === 'choice'}
        <Segmented
          name={id}
          label={fieldLabel(field)}
          options={field.choices.map((choice) => ({ value: choice, label: choiceLabel(field, choice) }))}
          value={form.values[field.name] ?? field.default ?? ''}
          disabled={busy !== null}
          onchange={(value) => { if (form !== null) form.values[field.name] = value; }} />
      {:else if field.kind === 'switch'}
        <label class="opt"><input {id} type="checkbox" role="switch" class="sw" bind:checked={form.flags[field.name]} disabled={busy !== null} /><span class="sr-only">{fieldLabel(field)}</span></label>
      {:else if field.kind === 'secret'}
        <input {id} type="password" class="narrow" autocomplete="new-password" spellcheck="false" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null} />
      {:else if field.kind === 'secret-text' || field.kind === 'certificate'}
        <textarea {id} rows="4" class="narrow mono" spellcheck="false" autocomplete="off" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null}></textarea>
      {:else}
        <input {id} type="text" class="narrow" autocomplete="off" spellcheck="false" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null} placeholder={field.default ?? ''} />
      {/if}
      {#if issue !== null}<span class="error-line">{issue}</span>{:else if hint !== null}<span class="hint">{hint}</span>{/if}
    </div>
  {/if}
{/snippet}

<section class="box wide" aria-label={t('secretSources.box.title')}>
  <h2>{t('secretSources.box.title')}<span>{t('secretSources.box.aside')}</span></h2>
  {#if data.secretSources.data === null || options === null}
    <StateMessage status={data.secretSources.data === null ? data.secretSources.status : page.options.status} error={data.secretSources.error ?? page.options.error} />
  {:else}
    {#if sources.length === 0}
      <p class="msg">{t('secretSources.box.none')}{#if !administrator} {t('secretSources.box.askAdministrator')}{/if}</p>
    {:else}
      <table class="secret-sources">
        <thead>
          <tr>
            <th scope="col">{t('secretSources.col.name')}</th>
            <th scope="col">{t('secretSources.col.kind')}</th>
            <th scope="col">{t('secretSources.col.location')}</th>
            <th scope="col">{t('secretSources.col.signIn')}</th>
            <th scope="col">{t('secretSources.col.refresh')}</th>
            <th scope="col" class="num">{t('secretSources.col.secrets')}</th>
            <th scope="col" class="num">{t('secretSources.col.on')}</th>
            {#if administrator}<th scope="col"><span class="sr-only">{t('secretSources.col.actions')}</span></th>{/if}
          </tr>
        </thead>
        <tbody>
          {#each sources as source (source.id)}
            <tr class={{ sel: form?.id === source.id }}>
              <th scope="row" class="wrap">{source.name}</th>
              <td>{kindName(source.kind)}</td>
              <td class="mono wrap">{sourceLocation(source) || t('secretSources.location.default')}</td>
              <td>{signInText(source)}</td>
              <td class="wrap">{t('secretSources.refreshText', { minutes: source.refreshMinutes, hours: source.maxStaleHours })}</td>
              <td class="num">{source.references}</td>
              <td class="num">
                {#if administrator}
                  <input type="checkbox" role="switch" class="sw" aria-label={t('secretSources.onAria', { name: source.name })} checked={source.enabled} disabled={busy !== null} onchange={(event) => void setEnabled(source, event.currentTarget.checked)} />
                {:else}
                  {source.enabled ? t('state.yes') : t('state.no')}
                {/if}
              </td>
              {#if administrator}
                <td class="acts">
                  <button type="button" class="linkish" disabled={busy !== null || options.kinds.every((entry) => entry.kind !== source.kind)} onclick={() => void edit(source)}>{t('secretSources.action.edit')}</button>
                  <button type="button" class="linkish acc" disabled={busy !== null} onclick={() => { removing = source; result = null; }}>{t('secretSources.action.delete')}</button>
                </td>
              {/if}
            </tr>
            {#if result?.at === source.id}<tr class="row-result"><td colspan={administrator ? 8 : 7}><ActionResult {outcome} tasks={false} /></td></tr>{/if}
          {/each}
        </tbody>
      </table>
    {/if}

    {#if removing !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="s-remove-title">
        <div class="stack">
          <strong id="s-remove-title">{t('secretSources.remove.question', { name: removing.name })}</strong>
          <span>{removing.references > 0 ? i18n.plural('secretSources.remove.inUse', removing.references) : t('secretSources.remove.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null || removing.references > 0} onclick={() => void remove()}>{busy === 'delete' ? t('busy.deleting') : t('secretSources.remove.confirm')}</button>
          <button type="button" disabled={busy !== null} onclick={() => (removing = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    {#if result?.at === boxAt}<ActionResult {outcome} tasks={false} />{/if}

    {#if form !== null && kind !== null}
      <div class="sep" role="group" aria-labelledby="s-form-title">
        <p class="msg"><strong class="value" id="s-form-title">{editing === null ? t('secretSources.form.addTitle') : t('secretSources.form.editTitle', { name: editing.name })}</strong><span class="sub block">{t('secretSources.form.intro')}</span></p>
        <div class="f">
          <span>{t('secretSources.form.kind')}</span>
          <div class="stack">
            {#if editing === null}
              <Segmented name="s-kind" label={t('secretSources.form.kind')} options={kindOptions} value={form.kind} disabled={busy !== null} onchange={changeKind} />
            {:else}
              <span>{kindName(form.kind)}</span>
            {/if}
            <span class="hint">{i18n.has(`secretSources.kindHint.${form.kind}`) ? t(`secretSources.kindHint.${form.kind}`) : ''}</span>
          </div>

          <label for="s-name">{t('secretSources.form.name')}</label>
          <div class="stack">
            <input id="s-name" type="text" class="narrow" maxlength="100" autocomplete="off" bind:value={form.name} disabled={busy !== null} aria-invalid={issueFor(issues, 'name') !== null} />
            {#if issueFor(issues, 'name') !== null}<span class="error-line">{issueFor(issues, 'name')}</span>{:else}<span class="hint">{t('secretSources.form.nameHint')}</span>{/if}
          </div>

          {#each basic as field (field.name)}
            {@render fieldRow(field)}
          {/each}

          <label for="s-refreshMinutes">{t('secretSources.form.refresh')}</label>
          <div class="stack">
            <div class="row nowrap"><input id="s-refreshMinutes" type="text" inputmode="numeric" class="mono num" maxlength="4" autocomplete="off" bind:value={form.refreshMinutes} disabled={busy !== null} aria-invalid={issueFor(issues, 'refreshMinutes') !== null} aria-describedby="s-refresh-unit" /><span class="unit" id="s-refresh-unit">{t('secretSources.form.minutes')}</span></div>
            {#if issueFor(issues, 'refreshMinutes') !== null}<span class="error-line">{issueFor(issues, 'refreshMinutes')}</span>{:else}<span class="hint">{t('secretSources.form.refreshHint')}</span>{/if}
          </div>

          <label for="s-maxStaleHours">{t('secretSources.form.stale')}</label>
          <div class="stack">
            <div class="row nowrap"><input id="s-maxStaleHours" type="text" inputmode="numeric" class="mono num" maxlength="3" autocomplete="off" bind:value={form.maxStaleHours} disabled={busy !== null} aria-invalid={issueFor(issues, 'maxStaleHours') !== null} aria-describedby="s-stale-unit" /><span class="unit" id="s-stale-unit">{t('secretSources.form.hours')}</span></div>
            {#if issueFor(issues, 'maxStaleHours') !== null}<span class="error-line">{issueFor(issues, 'maxStaleHours')}</span>{:else}<span class="hint">{t('secretSources.form.staleHint')}</span>{/if}
          </div>

          {#each advanced as field (field.name)}
            {@render fieldRow(field)}
          {/each}

          <label for="s-probe-path">{t('secretSources.probe.label')}</label>
          <div class="stack">
            <div class="row reading">
              <input id="s-probe-path" type="text" class="mono grow" autocomplete="off" spellcheck="false" placeholder={t(`secretSources.pathExample.${form.kind}`)} bind:value={probePath} disabled={busy !== null || probing} aria-label={t('secretChoice.path')} />
              <input id="s-probe-field" type="text" class="mono addr" autocomplete="off" spellcheck="false" placeholder={t('secretChoice.field')} bind:value={probeField} disabled={busy !== null || probing} aria-label={t('secretChoice.field')} />
              <button type="button" disabled={busy !== null || probing} onclick={() => void read()}>{probing ? t('secretSources.probe.reading') : t('secretSources.probe.read')}</button>
            </div>
            <ReadResult {probe} failure={probeFailure} reading={probing} hint={kind.fieldRequired ? t('secretSources.probe.hintField') : t('secretSources.probe.hint')} />
          </div>

          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy !== null} onclick={() => void save()}>{busy === 'save' ? (editing === null ? t('busy.adding') : t('busy.saving')) : editing === null ? t('secretSources.form.add') : t('secretSources.form.save')}</button>
            <button type="button" disabled={busy !== null} onclick={close}>{t('users.cancel')}</button>
          </div>
        </div>
        {#if result?.at === formAt}<ActionResult {outcome} tasks={false} />{/if}
      </div>
    {/if}
  {/if}
</section>
