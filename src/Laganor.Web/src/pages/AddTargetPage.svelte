<script lang="ts">
  import { onDestroy, tick, untrack } from 'svelte';
  import ChecksBox from '../components/target/ChecksBox.svelte';
  import ConnectionBox from '../components/target/ConnectionBox.svelte';
  import KindBox from '../components/target/KindBox.svelte';
  import ProtectionBox from '../components/target/ProtectionBox.svelte';
  import RetentionBox from '../components/target/RetentionBox.svelte';
  import TransferBox from '../components/target/TransferBox.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { i18n, t } from '../lib/i18n.svelte';
  import { allows } from '../lib/permissions';
  import { hrefFor, paths, router } from '../lib/router.svelte';
  import { backTarget, continueTarget, isReachable, resolveStep } from '../lib/setup';
  import { retentionProblem } from '../lib/retention';
  import { identifierProblem } from '../lib/sourceForm';
  import { fieldsBeforeAccount, missingFields } from '../lib/targetAccount';
  import { TargetDraftState } from '../lib/targetDraft.svelte';
  import { daysInRange, emptyTargetForm, isTargetDirty, isVisible, megabytes, validTime, wholeNumber, type TargetForm } from '../lib/targetForm';
  import { parseTargetStep, stepNumberOf, targetSteps, type TargetStepKey } from '../lib/targetWizard';

  interface Props {
    editId: string | null;
  }

  let { editId }: Props = $props();

  const data = useShell();
  const kinds = $derived(data.storageKinds.data ?? []);
  const target = new TargetDraftState(() => data.storageKinds.data ?? [], t);
  let initial: TargetForm = emptyTargetForm(null);
  let confirming = $state(false);
  let saved = false;
  let opening = $state(false);
  let openFailed = $state(false);
  const returnQuery = typeof window === 'undefined' ? new URLSearchParams() : new URLSearchParams(window.location.search);
  const returning = returnQuery.get('draft');
  const returned: 'connected' | 'failed' | null = returning === null ? null : returnQuery.get('authorization') === 'connected' ? 'connected' : returnQuery.has('authorization-error') ? 'failed' : null;
  if (returning !== null) {
    window.history.replaceState(window.history.state, '', window.location.pathname);
  }

  const administrator = $derived(allows(session.role, 'administer'));
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const existing = $derived((data.targets.data ?? []).map((item) => item.id).filter((id) => id !== editId));
  const editedName = $derived(editId === null ? null : ((data.targets.data ?? []).find((item) => item.id === editId)?.name ?? editId));
  const backHref = $derived(editId === null ? paths.targetList : hrefFor({ name: 'target', id: editId }));

  $effect(() => {
    const list = data.storageKinds.data;
    if (list !== null && list.length > 0 && target.form.kind === '' && !opening && !openFailed) {
      untrack(() => {
        if (returning !== null && administrator) {
          opening = true;
          void target.resume(returning).then((opened) => {
            opening = false;
            if (!opened && editId === null) {
              target.start(list[0] ?? null);
            }
            openFailed = !opened && editId !== null;
            initial = target.form;
          });
          return;
        }
        if (editId === null) {
          target.start(list[0] ?? null);
          initial = target.form;
          return;
        }
        if (!administrator) {
          return;
        }
        opening = true;
        void target.open(editId).then((opened) => {
          opening = false;
          openFailed = !opened;
          initial = target.form;
        });
      });
    }
  });

  let language = i18n.language;

  $effect(() => {
    const current = i18n.language;
    if (current !== language) {
      language = current;
      untrack(() => void target.refreshTexts());
    }
  });

  onDestroy(() => {
    if (!saved) {
      void target.discard();
    }
  });

  function cancel(): void {
    if (editId === null ? isTargetDirty(target.form, initial, target.kind) || target.draft !== null : JSON.stringify(target.form) !== JSON.stringify(initial)) {
      confirming = true;
      return;
    }
    if (editId !== null) {
      void target.discard();
    }
    router.navigate(backHref);
  }

  async function discard(): Promise<void> {
    confirming = false;
    await target.discard();
    router.navigate(backHref);
  }

  const visibleFields = $derived((target.kind?.description.fields ?? []).filter((field) => isVisible(field, target.form.values)));
  const hasAccount = $derived(visibleFields.some((field) => field.kind === 'authorization'));
  const connectionMissing = $derived(missingFields(visibleFields.filter((field) => field.kind !== 'authorization'), target.form, (name) => target.secretStored(name)));
  const kindDone = $derived(
    target.form.kind !== '' &&
      target.form.name.trim() !== '' &&
      (!target.form.identifierEdited || identifierProblem(target.form.identifier.trim(), existing) === null)
  );
  const transferDone = $derived(
    !target.form.limitOn || (megabytes(target.form.limitMegabytes) !== null && validTime(target.form.from) && validTime(target.form.to) && daysInRange(target.form.days) !== null)
  );
  const retentionIssue = $derived(retentionProblem(target.form));
  const retentionDone = $derived(retentionIssue === null);
  const steps = $derived(
    targetSteps({
      hasAccount,
      editing: editId !== null,
      kindDone,
      connectionDone: connectionMissing.length === 0 && target.synced,
      accountDone: target.draft?.authorization?.connected === true,
      testDone: target.test?.success === true,
      transferDone,
      retentionDone
    })
  );
  const requested = $derived(parseTargetStep(router.location.includes('?') ? router.location.slice(router.location.indexOf('?')) : '', steps.length));
  const shown = $derived(resolveStep(steps, requested));
  const shownKey = $derived<TargetStepKey>(steps.find((step) => step.number === shown)?.key ?? 'kind');
  const shownState = $derived(steps.find((step) => step.number === shown)?.state ?? 'open');
  const next = $derived(continueTarget(steps, shown));
  const previous = $derived(backTarget(steps, shown));
  const nextKey = $derived(next === null ? null : (steps.find((step) => step.number === next)?.key ?? null));
  const basePath = $derived(editId === null ? paths.addTarget : `${hrefFor({ name: 'target', id: editId })}/edit`);
  let heading = $state<HTMLHeadingElement | null>(null);
  let moving = $state(false);

  function stepHref(number: number): string {
    return `${basePath}?step=${number}`;
  }

  async function go(number: number): Promise<void> {
    router.navigate(stepHref(number));
    await tick();
    heading?.focus();
  }

  async function advance(): Promise<void> {
    if (next === null) {
      return;
    }
    if (shownKey === 'connection') {
      moving = true;
      const ok = await target.sync();
      moving = false;
      if (!ok) {
        return;
      }
    }
    const destination = continueTarget(steps, shown);
    if (destination !== null) {
      await go(destination);
    }
  }

  const stepName = (key: TargetStepKey): string => t(`addTarget.step.${key}`);
  const continueBlocked = $derived(
    moving ||
      target.busy !== null ||
      (shownKey === 'kind' && !kindDone) ||
      (shownKey === 'connection' && connectionMissing.length > 0) ||
      (shownKey !== 'connection' && shownKey !== 'kind' && shownState !== 'done')
  );
  const blockedReason = $derived.by((): string => {
    if (shownKey === 'kind' && !kindDone) {
      return t('addTarget.wizard.needName');
    }
    if (shownKey === 'connection' && connectionMissing.length > 0) {
      return t('addTarget.connection.accountMissing', { fields: connectionMissing.map((field) => field.label).join(', ') });
    }
    if (shownKey === 'account' && shownState !== 'done') {
      return t('addTarget.wizard.needAccount');
    }
    if (shownKey === 'test' && shownState !== 'done') {
      return t('addTarget.wizard.needTest');
    }
    if (shownKey === 'transfer' && !transferDone) {
      return t('addTarget.wizard.needTransfer');
    }
    if (shownKey === 'retention' && retentionIssue !== null) {
      return t(retentionIssue === 'keepsNothing' ? 'addTarget.retention.keepsNothing' : retentionIssue === 'daysRange' ? 'addTarget.retention.daysRange' : 'addTarget.retention.invalid');
    }
    return '';
  });

  $effect(() => {
    if (requested !== null || target.form.kind === '' || opening || (returning !== null && target.draft === null)) {
      return;
    }
    untrack(() => {
      const destination = returned === null ? shown : returned === 'connected' ? stepNumberOf(steps, 'test') : stepNumberOf(steps, 'account');
      router.navigate(stepHref(destination ?? shown), { replace: true });
    });
  });

  const review = $derived.by((): { key: TargetStepKey; text: string }[] => {
    const form = target.form;
    const kind = target.kind;
    const rows: { key: TargetStepKey; text: string }[] = [
      { key: 'kind', text: `${kind?.description.displayName ?? form.kind}, ${form.name.trim()}` }
    ];
    const connection = visibleFields
      .filter((field) => field.kind !== 'authorization' && field.kind !== 'host-key')
      .map((field) => {
        if (field.secret) {
          return `${field.label}: ${form.choices[field.name]?.mode === 'external' ? t('addTarget.review.external') : t('addTarget.review.stored')}`;
        }
        const value = form.values[field.name];
        const text = typeof value === 'boolean' ? (value ? t('addTarget.review.on') : t('addTarget.review.off')) : (field.choices.find((choice) => choice.value === value)?.label ?? value);
        return text === '' ? null : `${field.label}: ${text}`;
      })
      .filter((text): text is string => text !== null);
    rows.push({ key: 'connection', text: connection.join('; ') });
    if (hasAccount) {
      const account = visibleFields.find((field) => field.kind === 'authorization');
      const value = account === undefined ? '' : form.values[account.name];
      rows.push({ key: 'account', text: typeof value === 'string' && value !== '' ? t('addTarget.connection.accountConnectedAs', { account: value }) : t('addTarget.connection.accountConnected') });
    }
    rows.push({ key: 'protection', text: form.lockOn ? t('addTarget.review.lockOn', { days: form.lockDays }) : t('addTarget.review.lockOff') });
    rows.push({
      key: 'transfer',
      text: `${form.limitOn ? t('addTarget.review.limit', { limit: form.limitMegabytes, from: form.from, to: form.to }) : t('addTarget.review.noLimit')} ${t(`addTarget.transfer.retry.${form.retry}`)}.`
    });
    rows.push({
      key: 'retention',
      text: form.retentionMode === 'days'
        ? i18n.plural('addTarget.review.retentionDays', wholeNumber(form.keepDays) ?? 0)
        : t('addTarget.review.retention', { daily: form.keepDaily, perDay: form.keepPerDay, weekly: form.keepWeekly, monthly: form.keepMonthly, yearly: form.keepYearly })
    });
    return rows;
  });

  const canSaveChanges = $derived(!(target.draft?.targetEnabled ?? false) || target.draft?.canEnable === true);
  const saveHint = $derived.by((): string => {
    if (target.busy === 'checks') {
      return t('addTarget.save.waiting');
    }
    if (editId !== null) {
      const copies = target.draft?.committedCopies ?? 0;
      return [target.draft?.targetEnabled ? t('editTarget.saveHintEnabled') : t('editTarget.saveHintDisabled'), copies > 0 ? i18n.plural('editTarget.copiesChecked', copies) : ''].filter((part) => part !== '').join(' ');
    }
    return target.draft?.canEnable === true ? t('addTarget.save.ready') : t('addTarget.save.blocked');
  });

  async function save(enable: boolean): Promise<void> {
    const created = await target.save(enable);
    if (created !== null) {
      saved = true;
      await data.loadInventory();
      router.navigate(hrefFor({ name: 'target', id: created.id }));
    }
  }
</script>

<svelte:head>
  <title>{editedName === null ? t('addTarget.title') : t('editTarget.title', { name: editedName })} - Laganor</title>
</svelte:head>

<div class="obj">
  <div class="ohead">
    <nav aria-label={t('pane.breadcrumb')}>
      <ol class="crumb mono">
        <li><a href={paths.host}>{hostName}</a></li>
        <li><a href={paths.targetList}>{t('tree.storageTargets')}</a></li>
        {#if editId !== null && editedName !== null}
          <li><a href={hrefFor({ name: 'target', id: editId })}>{editedName}</a></li>
          <li><span aria-current="page">{t('editSource.crumb')}</span></li>
        {:else}
          <li><span aria-current="page">{t('addTarget.newTarget')}</span></li>
        {/if}
      </ol>
    </nav>
    {#if editedName === null}
      <div class="title"><h1>{t('addTarget.title')}</h1><span class="desc">{t('addTarget.description')}</span></div>
    {:else}
      <div class="title"><h1>{t('editTarget.title', { name: editedName })}</h1><span class="desc">{t('editTarget.description')}</span></div>
    {/if}
  </div>
  <div class="tb"><button type="button" onclick={cancel}>{t('addSource.cancel')}</button></div>
</div>
{#if confirming}
  <div class="confirm-bar" role="alertdialog" aria-labelledby="t-discard-text">
    <span id="t-discard-text">{editId === null ? t('addTarget.discard.text') : t('editTarget.discard')}</span>
    <div class="tb">
      <button type="button" class="pri" onclick={() => void discard()}>{t('addSource.discard.confirm')}</button>
      <button type="button" onclick={() => (confirming = false)}>{t('addSource.discard.keep')}</button>
    </div>
  </div>
{/if}
{#if !administrator}
  <div class="content single"><p class="msg">{t('addTarget.administratorsOnly')}</p></div>
{:else if (editId !== null && target.draft === null) || (returning !== null && opening)}
  <div class="content single">
    {#if openFailed}
      <p class="msg err" role="alert">{target.failure?.error.title ?? t('editTarget.openFailed')}{#if target.failure?.error.code}<span class="code mono">{target.failure.error.code}</span>{/if}</p>
    {:else}
      <p class="msg" role="status">{t('editSource.opening')}</p>
    {/if}
  </div>
{:else}
  <div class="content wizard">
    <nav class="wizard-rail" aria-label={t('addTarget.wizard.steps')}>
      <ol>
        {#each steps as step (step.number)}
          {const current = $derived(shown === step.number)}
          <li class={{ done: step.state === 'done', cur: current }}>
            {#if isReachable(steps, step.number)}
              <a href={stepHref(step.number)} aria-current={current ? 'step' : undefined} onclick={(event) => { event.preventDefault(); void go(step.number); }}>
                <span class="dot mono">{step.number}</span>
                <span class="lbl">{stepName(step.key)}</span>
                <span class={['meta', { 'tx-warn': step.state === 'open' && !current }]}>{t(`wizard.state.${step.state}`)}</span>
              </a>
            {:else}
              <span class="off" aria-disabled="true">
                <span class="dot mono">{step.number}</span>
                <span class="lbl">{stepName(step.key)}</span>
              </span>
            {/if}
          </li>
        {/each}
      </ol>
    </nav>
    <section class="wizard-card" aria-labelledby="t-step-title">
      <header class="wizard-card-head">
        <span class="mono guide-count">{t('wizard.stepOf', { number: shown, count: steps.length })}</span>
        <h2 id="t-step-title" bind:this={heading} tabindex="-1">{stepName(shownKey)}</h2>
        <p class="guide-intro">{t(`addTarget.intro.${shownKey}`, { kind: target.kind?.description.displayName ?? '' })}</p>
      </header>
      <form class="wizard-card-body" novalidate aria-label={stepName(shownKey)} onsubmit={(event) => { event.preventDefault(); void advance(); }}>
        {#if shownKey === 'kind'}
          <KindBox {target} {kinds} {existing} locked={editId !== null} />
        {:else if shownKey === 'connection'}
          <ConnectionBox {target} part="fields" />
        {:else if shownKey === 'account'}
          <ConnectionBox {target} part="account" {returned} />
        {:else if shownKey === 'test'}
          <ConnectionBox {target} part="test" {returned} />
        {:else if shownKey === 'protection'}
          <ProtectionBox {target} />
        {:else if shownKey === 'transfer'}
          <TransferBox {target} />
        {:else if shownKey === 'retention'}
          <RetentionBox {target} />
        {:else}
          <dl class="review" aria-label={t('addTarget.review.title')}>
            {#each review as row (row.key)}
              <dt>{stepName(row.key)}</dt>
              <dd><span>{row.text}</span>{#if stepNumberOf(steps, row.key) !== null}<button type="button" class="linkish" onclick={() => void go(stepNumberOf(steps, row.key) ?? 1)}>{t('addTarget.review.change')}</button>{/if}</dd>
            {/each}
          </dl>
          <ChecksBox {target} />
        {/if}
      </form>
      <footer class="tb wizard-card-foot">
        {#if previous !== null}<button type="button" onclick={() => void go(previous)}>{t('wizard.back')}</button>{/if}
        <span class="grow"></span>
        {#if shownKey === 'checks'}
          <span class="hint" id="t-save-hint">{saveHint}</span>
          {#if editId !== null}
            <button type="button" class="pri" disabled={target.busy !== null || !canSaveChanges} aria-describedby="t-save-hint" onclick={() => void save(false)}>{t('editSource.save')}</button>
          {:else}
            <button type="button" disabled={target.busy !== null || target.form.kind === ''} aria-describedby="t-save-hint" onclick={() => void save(false)}>{t('addTarget.save.disabled')}</button>
            <button type="button" class="pri" disabled={target.busy !== null || target.draft?.canEnable !== true} aria-describedby="t-save-hint" onclick={() => void save(true)}>{t('addTarget.save.enabled')}</button>
          {/if}
        {:else if next !== null && nextKey !== null}
          <span class="hint" id="t-wizard-why">{blockedReason}</span>
          <button type="button" class="pri" disabled={continueBlocked} aria-describedby="t-wizard-why" onclick={() => void advance()}>{moving ? t('addTarget.wizard.saving') : t('wizard.continue', { step: stepName(nextKey) })}</button>
        {/if}
      </footer>
    </section>
  </div>
{/if}
