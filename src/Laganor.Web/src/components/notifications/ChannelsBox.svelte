<script lang="ts">
  import { onDestroy, tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { NotificationChannel, NotificationDelivery, NotificationField, NotificationKind } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, runningOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import {
    channelFormIssues,
    channelFormOf,
    channelRequestOf,
    deliveryReason,
    eventsSummary,
    fieldKey,
    fieldVisible,
    newChannelForm,
    scopeSummary,
    type ChannelForm,
    type ChannelScope
  } from '../../lib/notifications';
  import type { NotificationsPageState } from '../../lib/notificationsPage.svelte';
  import { firstIssueField, issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import { choiceOf } from '../../lib/secretSources';
  import Segmented from '../Segmented.svelte';
  import SecretChoice from '../secrets/SecretChoice.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: NotificationsPageState;
    administrator: boolean;
    onchanged: () => Promise<void>;
  }

  let { page, administrator, onchanged }: Props = $props();

  const noChoice = choiceOf(null);

  const data = useShell();
  const kit = { t, plural: i18n.plural };
  const options = $derived(page.options.data);
  const channels = $derived([...(data.notificationChannels.data ?? [])].sort((a, b) => a.name.localeCompare(b.name)));
  const sources = $derived([...(data.sources.data ?? [])].sort((a, b) => a.name.localeCompare(b.name)));
  const sourceNames = $derived(new Map(sources.map((source) => [source.id, source.name])));

  let form = $state<ChannelForm | null>(null);
  let issues = $state<FieldIssue[]>([]);
  let busy = $state<'save' | 'delete' | 'switch' | null>(null);
  let testing = $state<string | null>(null);
  let removing = $state<NotificationChannel | null>(null);
  let result = $state<{ at: string; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(result === null ? null : result.outcomeOf());
  const formAt = 'form';
  const boxAt = 'box';

  const editing = $derived(form?.id == null ? null : (channels.find((channel) => channel.id === form?.id) ?? null));
  const kind = $derived(form === null ? null : (options?.kinds.find((entry) => entry.kind === form?.kind) ?? null));
  const storedSecrets = $derived((editing?.secrets ?? []).filter((secret) => secret.set).map((secret) => secret.name));
  const referencedSecrets = $derived((editing?.secrets ?? []).filter((secret) => secret.reference != null).map((secret) => secret.name));
  const kindOptions = $derived((options?.kinds ?? []).map((entry) => ({ value: entry.kind, label: kindName(entry.kind) })));
  const languageOptions = $derived((options?.languages ?? []).map((language) => ({ value: language, label: i18n.has(`language.${language}`) ? t(`language.${language}`) : language, lang: language })));
  const scopeOptions = $derived<{ value: ChannelScope; label: string }[]>([
    { value: 'all', label: t('notify.form.scope.all') },
    { value: 'chosen', label: t('notify.form.scope.chosen') }
  ]);

  $effect(() => {
    if (page.adding && form === null && options !== null) {
      const first = options.kinds[0];
      if (first !== undefined) {
        open(newChannelForm(first, options, i18n.language));
      }
    }
  });

  onDestroy(() => {
    form = null;
  });

  function kindName(value: string): string {
    return i18n.has(`notify.kind.${value}`) ? t(`notify.kind.${value}`) : value;
  }

  function fieldLabel(field: NotificationField): string {
    const key = `notify.field.${form?.kind}.${field.name}`;
    return i18n.has(key) ? t(key) : field.name;
  }

  function fieldHint(field: NotificationField): string | null {
    if (field.secret && storedSecrets.includes(field.name)) {
      return t('notify.form.secretStored');
    }
    const key = `notify.hint.${form?.kind}.${field.name}`;
    return i18n.has(key) ? t(key) : null;
  }

  function choiceLabel(field: NotificationField, choice: string): string {
    const key = `notify.choice.${form?.kind}.${field.name}.${choice}`;
    return i18n.has(key) ? t(key) : choice;
  }

  function open(next: ChannelForm): void {
    form = next;
    issues = [];
    result = null;
    removing = null;
  }

  function close(): void {
    form = null;
    issues = [];
    page.adding = false;
    page.editingId = null;
  }

  async function edit(channel: NotificationChannel): Promise<void> {
    const channelKind = options?.kinds.find((entry) => entry.kind === channel.kind);
    if (channelKind === undefined) {
      return;
    }
    page.adding = false;
    page.editingId = channel.id;
    open(channelFormOf(channel, channelKind));
    await tick();
    document.getElementById('n-name')?.scrollIntoView({ block: 'nearest' });
    document.getElementById('n-name')?.focus();
  }

  function changeKind(value: string): void {
    const next = options?.kinds.find((entry) => entry.kind === value);
    if (form === null || options === null || next === undefined) {
      return;
    }
    const fresh = newChannelForm(next, options, form.language);
    form = { ...fresh, name: form.name, events: form.events, scope: form.scope, sourceIds: form.sourceIds };
    issues = [];
  }

  function toggle(list: string[], value: string, on: boolean): string[] {
    return on ? (list.includes(value) ? list : [...list, value]) : list.filter((item) => item !== value);
  }

  function inputId(field: string): string {
    return `n-${field.replace('.', '-')}`;
  }

  async function focusIssue(order: readonly string[]): Promise<void> {
    const field = firstIssueField(issues, order);
    if (field !== null) {
      await tick();
      const id = inputId(field);
      (document.getElementById(id) ?? document.querySelector<HTMLElement>(`input[name="${id}"]:checked`) ?? document.querySelector<HTMLElement>(`input[name="${id}"]`))?.focus();
    }
  }

  async function save(): Promise<void> {
    if (form === null || kind === null || options === null) {
      return;
    }
    const order = ['name', ...kind.fields.map(fieldKey), 'events', 'sourceIds'];
    result = null;
    issues = channelFormIssues(form, kind, storedSecrets, kit, referencedSecrets);
    if (issues.length > 0) {
      await focusIssue(order);
      return;
    }
    busy = 'save';
    const adding = editing === null;
    try {
      const body = channelRequestOf(form, kind, options.events);
      const name = body.name ?? '';
      if (editing === null) {
        await api.post<NotificationChannel>('/notification-channels', body);
        result = { at: boxAt, outcomeOf: doneOf(() => t('result.added'), () => t('notify.done.added', { name })) };
      } else {
        await api.put<NotificationChannel>(`/notification-channels/${encodeURIComponent(editing.id)}`, body, { ifMatch: editing.version });
        result = { at: boxAt, outcomeOf: doneOf(() => t('result.saved'), () => t('notify.done.saved', { name })) };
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
    if (issues.length > 0) {
      await focusIssue(order);
    }
  }

  async function setEnabled(channel: NotificationChannel, on: boolean): Promise<void> {
    busy = 'switch';
    const name = channel.name;
    result = { at: channel.id, outcomeOf: runningOf(() => t('busy.saving')) };
    try {
      await api.post(`/notification-channels/${encodeURIComponent(channel.id)}/${on ? 'enable' : 'disable'}`, undefined, { ifMatch: channel.version });
      result = { at: channel.id, outcomeOf: doneOf(() => t(on ? 'result.switchedOn' : 'result.switchedOff'), () => t(on ? 'notify.done.on' : 'notify.done.off', { name })) };
    } catch (error) {
      result = { at: channel.id, outcomeOf: errorOutcome(() => t('result.notChanged'), error, t) };
    } finally {
      await onchanged();
      busy = null;
    }
  }

  async function test(channel: NotificationChannel): Promise<void> {
    testing = channel.id;
    const name = channel.name;
    result = { at: channel.id, outcomeOf: runningOf(() => t('notify.action.testing'), () => t('notify.test.sending', { name })) };
    try {
      const delivery = (await api.post<NotificationDelivery>(`/notification-channels/${encodeURIComponent(channel.id)}/test`)).data;
      if (delivery.outcome === 'delivered') {
        result = { at: channel.id, outcomeOf: doneOf(() => t('result.sent'), () => t('notify.test.delivered', { name })) };
      } else {
        const reason = deliveryReason(delivery);
        result = { at: channel.id, outcomeOf: failedOf(() => t('result.notSent'), () => t('notify.test.failed', { name, reason }), null, delivery.errorCode) };
      }
    } catch (error) {
      result = { at: channel.id, outcomeOf: errorOutcome(() => t('result.notSent'), error, t) };
    } finally {
      await onchanged();
      testing = null;
    }
  }

  async function remove(): Promise<void> {
    const channel = removing;
    if (channel === null) {
      return;
    }
    busy = 'delete';
    const name = channel.name;
    result = null;
    try {
      await api.delete(`/notification-channels/${encodeURIComponent(channel.id)}`, { ifMatch: channel.version });
      result = { at: boxAt, outcomeOf: doneOf(() => t('result.deleted'), () => t('notify.done.deleted', { name })) };
      removing = null;
      if (form?.id === channel.id) {
        close();
      }
    } catch (error) {
      result = { at: boxAt, outcomeOf: errorOutcome(() => t('result.notDeleted'), error, t) };
    } finally {
      await onchanged();
      busy = null;
    }
  }

  function kindOf(channel: NotificationChannel): NotificationKind | undefined {
    return options?.kinds.find((entry) => entry.kind === channel.kind);
  }
</script>

<section class="box wide" aria-label={t('notify.channels.title')}>
  <h2>{t('notify.channels.title')}<span>{t('notify.channels.aside')}</span></h2>
  {#if data.notificationChannels.data === null || options === null}
    <StateMessage status={data.notificationChannels.data === null ? data.notificationChannels.status : page.options.status} error={data.notificationChannels.error ?? page.options.error} />
  {:else}
    {#if channels.length === 0}
      <p class="msg">{t('notify.channels.none')}{#if !administrator} {t('notify.channels.askAdministrator')}{/if}</p>
    {:else}
      <table class="channels">
        <thead>
          <tr>
            <th scope="col">{t('notify.col.name')}</th>
            <th scope="col">{t('notify.col.kind')}</th>
            <th scope="col">{t('notify.col.events')}</th>
            <th scope="col">{t('notify.col.sources')}</th>
            <th scope="col">{t('notify.col.language')}</th>
            <th scope="col">{t('notify.col.last')}</th>
            <th scope="col" class="num">{t('notify.col.on')}</th>
            {#if administrator}<th scope="col"><span class="sr-only">{t('notify.col.actions')}</span></th>{/if}
          </tr>
        </thead>
        <tbody>
          {#each channels as channel (channel.id)}
            {const last = $derived(channel.lastDelivery)}
            <tr class={{ sel: form?.id === channel.id }}>
              <th scope="row" class="wrap">{channel.name}</th>
              <td>{kindName(channel.kind)}</td>
              <td>{eventsSummary(channel.events, options, kit)}</td>
              <td class={{ wrap: channel.sourceIds != null }}>{scopeSummary(channel, sourceNames, kit)}</td>
              <td>{i18n.has(`language.${channel.language}`) ? t(`language.${channel.language}`) : channel.language}</td>
              {#if last == null}
                <td class="wrap">{t('notify.last.none')}</td>
              {:else if last.outcome === 'delivered'}
                <td class="wrap">{t('notify.last.delivered', { time: formatUtcMinute(last.finishedUtc) })}</td>
              {:else}
                <td class="wrap tx-bad">{t('notify.last.failed', { time: formatUtcMinute(last.finishedUtc), reason: deliveryReason(last) })}</td>
              {/if}
              <td class="num">
                {#if administrator}
                  <input type="checkbox" role="switch" class="sw" aria-label={t('notify.onAria', { name: channel.name })} checked={channel.enabled} disabled={busy !== null} onchange={(event) => void setEnabled(channel, event.currentTarget.checked)} />
                {:else}
                  {channel.enabled ? t('state.yes') : t('state.no')}
                {/if}
              </td>
              {#if administrator}
                <td class="acts">
                  <button type="button" class="linkish" disabled={busy !== null || kindOf(channel) === undefined} onclick={() => void edit(channel)}>{t('notify.action.edit')}</button>
                  <button type="button" class="linkish" disabled={busy !== null || testing !== null} onclick={() => void test(channel)}>{testing === channel.id ? t('notify.action.testing') : t('notify.action.test')}</button>
                  <button type="button" class="linkish acc" disabled={busy !== null} onclick={() => { removing = channel; result = null; }}>{t('notify.action.delete')}</button>
                </td>
              {/if}
            </tr>
            {#if result?.at === channel.id}<tr class="row-result"><td colspan={administrator ? 8 : 7}><ActionResult {outcome} tasks={false} /></td></tr>{/if}
          {/each}
        </tbody>
      </table>
    {/if}

    {#if removing !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="n-remove-title">
        <div class="stack">
          <strong id="n-remove-title">{t('notify.remove.question', { name: removing.name })}</strong>
          <span>{t('notify.remove.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy !== null} onclick={() => void remove()}>{busy === 'delete' ? t('busy.deleting') : t('notify.remove.confirm')}</button>
          <button type="button" disabled={busy !== null} onclick={() => (removing = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    {#if result?.at === boxAt}<ActionResult {outcome} tasks={false} />{/if}

    {#if form !== null && kind !== null}
      <div class="sep" role="group" aria-labelledby="n-form-title">
        <p class="msg"><strong class="value" id="n-form-title">{editing === null ? t('notify.form.addTitle') : t('notify.form.editTitle', { name: editing.name })}</strong><span class="sub block">{t('notify.form.intro')}</span></p>
        <div class="f">
          <span>{t('notify.form.kind')}</span>
          <div class="stack">
            {#if editing === null}
              <Segmented name="n-kind" label={t('notify.form.kind')} options={kindOptions} value={form.kind} disabled={busy !== null} onchange={changeKind} />
            {:else}
              <span>{kindName(form.kind)}</span>
            {/if}
            <span class="hint">{i18n.has(`notify.kindHint.${form.kind}`) ? t(`notify.kindHint.${form.kind}`) : ''}</span>
          </div>

          <label for="n-name">{t('notify.form.name')}</label>
          <div class="stack">
            <input id="n-name" type="text" class="narrow" maxlength="100" autocomplete="off" bind:value={form.name} disabled={busy !== null} aria-invalid={issueFor(issues, 'name') !== null} />
            {#if issueFor(issues, 'name') !== null}<span class="error-line">{issueFor(issues, 'name')}</span>{:else}<span class="hint">{t('notify.form.nameHint')}</span>{/if}
          </div>

          {#each kind.fields.filter((item) => fieldVisible(item, form!.values)) as field (field.name)}
            {const key = $derived(fieldKey(field))}
            {const id = $derived(inputId(key))}
            {const issue = $derived(issueFor(issues, key))}
            {const hint = $derived(fieldHint(field))}
            {#if field.kind === 'secret'}
              <SecretChoice
                {id}
                label={fieldLabel(field)}
                choice={form.choices[field.name] ?? noChoice}
                {issues}
                prefix="secretReferences.{field.name}"
                disabled={busy !== null}
                storedHint={referencedSecrets.includes(field.name) && (form.choices[field.name] ?? noChoice).mode === 'stored' ? t('secretChoice.replaceReference') : null}
                onchange={(choice) => { if (form !== null) form.choices = { ...form.choices, [field.name]: choice }; }}>
                {#snippet stored()}
                  <input {id} type="password" class="narrow" autocomplete="new-password" spellcheck="false" bind:value={form!.values[field.name]} disabled={busy !== null} aria-describedby="{id}-hint" aria-invalid={issue !== null || issueFor(issues, `secretReferences.${field.name}`) !== null} />
                  {#if issueFor(issues, `secretReferences.${field.name}`) !== null}<span class="error-line">{issueFor(issues, `secretReferences.${field.name}`)}</span>{:else if issue !== null}<span class="error-line">{issue}</span>{:else if hint !== null && !referencedSecrets.includes(field.name)}<span class="hint" id="{id}-hint">{hint}</span>{/if}
                {/snippet}
              </SecretChoice>
            {:else}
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
                  value={form.values[field.name] ?? ''}
                  disabled={busy !== null}
                  onchange={(value) => { if (form !== null) form.values[field.name] = value; }} />
              {:else if field.kind === 'switch'}
                <label class="opt"><input {id} type="checkbox" role="switch" class="sw" bind:checked={form.flags[field.name]} disabled={busy !== null} aria-describedby="{id}-hint" /><span class="sr-only">{fieldLabel(field)}</span></label>
              {:else if field.kind === 'list'}
                <textarea {id} rows="3" class="narrow" spellcheck="false" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null}></textarea>
              {:else if field.kind === 'number'}
                <input {id} type="text" inputmode="numeric" class="num" maxlength="5" autocomplete="off" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null} />
              {:else}
                <input {id} type="text" class="narrow" autocomplete="off" spellcheck="false" bind:value={form.values[field.name]} disabled={busy !== null} aria-invalid={issue !== null} />
              {/if}
              {#if issue !== null}<span class="error-line">{issue}</span>{:else if hint !== null}<span class="hint" id="{id}-hint">{hint}</span>{/if}
            </div>
            {/if}
          {/each}

          <span>{t('notify.form.events')}</span>
          <div class="stack">
            <div class="swl picker narrow" role="group" aria-label={t('notify.form.events')}>
              {#each options.events as event, index (event)}
                <label>
                  <span>{t(`notify.event.${event}`)}</span>
                  <input id={index === 0 ? 'n-events' : undefined} type="checkbox" role="switch" class="sw" checked={form.events.includes(event)} disabled={busy !== null} onchange={(change) => { if (form !== null) form.events = toggle(form.events, event, change.currentTarget.checked); }} />
                </label>
              {/each}
            </div>
            {#if issueFor(issues, 'events') !== null}<span class="error-line">{issueFor(issues, 'events')}</span>{:else}<span class="hint">{t('notify.form.eventsHint')}</span>{/if}
          </div>

          <span>{t('notify.form.sources')}</span>
          <div class="stack">
            <Segmented name="n-scope" label={t('notify.form.sources')} options={scopeOptions} value={form.scope} disabled={busy !== null} onchange={(value) => { if (form !== null) form.scope = value; }} />
            {#if form.scope === 'chosen'}
              {#if sources.length === 0}
                <span class="hint">{t('notify.form.noSources')}</span>
              {:else}
                <div class="swl picker narrow" role="group" aria-label={t('notify.form.scope.chosen')}>
                  {#each sources as source, index (source.id)}
                    <label>
                      <span>{source.name}</span>
                      <input id={index === 0 ? 'n-sourceIds' : undefined} type="checkbox" role="switch" class="sw" checked={form.sourceIds.includes(source.id)} disabled={busy !== null} onchange={(change) => { if (form !== null) form.sourceIds = toggle(form.sourceIds, source.id, change.currentTarget.checked); }} />
                    </label>
                  {/each}
                </div>
              {/if}
            {/if}
            {#if issueFor(issues, 'sourceIds') !== null}<span class="error-line">{issueFor(issues, 'sourceIds')}</span>{:else}<span class="hint">{form.scope === 'all' ? t('notify.form.scopeAllHint') : t('notify.form.scopeChosenHint')}</span>{/if}
          </div>

          <span>{t('notify.form.language')}</span>
          <div class="stack">
            <Segmented name="n-language" label={t('notify.form.language')} options={languageOptions} value={form.language} disabled={busy !== null} onchange={(value) => { if (form !== null) form.language = value; }} />
            {#if issueFor(issues, 'language') !== null}<span class="error-line">{issueFor(issues, 'language')}</span>{:else}<span class="hint">{t('notify.form.languageHint')}</span>{/if}
          </div>

          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy !== null} onclick={() => void save()}>{busy === 'save' ? (editing === null ? t('busy.adding') : t('busy.saving')) : editing === null ? t('notify.form.add') : t('notify.form.save')}</button>
            <button type="button" disabled={busy !== null} onclick={close}>{t('users.cancel')}</button>
          </div>
        </div>
        {#if result?.at === formAt}<ActionResult {outcome} tasks={false} />{/if}
      </div>
    {/if}
  {/if}
</section>
