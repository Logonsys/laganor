<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import { doneOf, failedOf, runningOf, type OutcomeOf } from '../../lib/actionResult';
  import { api } from '../../lib/app.svelte';
  import type { ConfigurationImport, Operation, Recovery, RecoverySecret, RecoveryTarget } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { readFileText } from '../../lib/download';
  import { describeError, errorOutcome } from '../../lib/errors';
  import { onDestroy } from 'svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { waitForOperation } from '../../lib/operations';
  import { currentStep, missingSecrets, ownerRoute, recoverySteps, secretIsMultiline, secretKey, secretLabel, secretUpdate, type RecoveryStepId } from '../../lib/recovery';
  import type { Resource } from '../../lib/resource.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    recovery: Resource<Recovery>;
    onchanged: () => Promise<void>;
  }

  let { recovery, onchanged }: Props = $props();

  const configurationLimit = 8 * 1024 * 1024;

  const data = useShell();
  const value = $derived(recovery.data);
  const steps = $derived(value === null ? [] : recoverySteps(value));
  const current = $derived(currentStep(steps));
  const missing = $derived(value === null ? [] : missingSecrets(value));
  const storageKinds = $derived(data.storageKinds.data ?? []);
  const stepNumber = (id: RecoveryStepId): number => steps.findIndex((step) => step.id === id) + 1;

  let fileInput = $state<HTMLInputElement | null>(null);
  let configuration = $state<string | null>(null);
  let fileName = $state<string | null>(null);
  let busy = $state<'secret' | 'import' | 'rebuild' | null>(null);
  let progress = $state<Record<string, { state: 'waiting' | 'running' | 'done' | 'failed'; text?: () => string }>>({});
  const showResult = $derived(Object.keys(progress).length > 0 || (value?.targets.some((target) => !target.enabled) ?? false));
  let result = $state<{ step: RecoveryStepId; row?: string; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(result === null ? null : result.outcomeOf());
  let values = $state<Record<string, string>>({});
  let savingKey = $state<string | null>(null);

  onDestroy(() => {
    values = {};
    configuration = null;
  });

  async function saveSecret(secret: RecoverySecret): Promise<void> {
    const key = secretKey(secret);
    const typed = values[key] ?? '';
    if (typed === '') {
      return;
    }
    busy = 'secret';
    result = null;
    try {
      const update = secretUpdate(secret, typed);
      const current = await api.get<unknown>(update.path);
      await api.put<unknown>(update.path, update.body, { ifMatch: current.etag });
      delete values[key];
      const owner = secret.ownerName;
      result = { step: 'secrets', outcomeOf: doneOf(() => t('result.saved'), () => t('recovery.secrets.saved', { field: secretLabel(secret, storageKinds, t, i18n.has), owner })) };
      await onchanged();
    } catch (error) {
      result = { step: 'secrets', row: key, outcomeOf: errorOutcome(() => t('result.notSaved'), error, t) };
    } finally {
      busy = null;
    }
  }

  const ownerTypeKey = (type: string): string =>
    type === 'source'
      ? 'recovery.owner.source'
      : type === 'storage-target'
        ? 'recovery.owner.target'
        : type === 'sso'
          ? 'recovery.owner.sso'
          : type === 'secret-source'
            ? 'recovery.owner.secretSource'
            : 'recovery.owner.channel';

  async function chooseFile(event: Event): Promise<void> {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (file === undefined) {
      return;
    }
    result = null;
    try {
      configuration = await readFileText(file, configurationLimit);
      fileName = file.name;
    } catch {
      configuration = null;
      fileName = null;
      result = { step: 'configuration', outcomeOf: failedOf(() => t('keys.import.notRead'), () => t('recovery.configuration.tooLarge')) };
    }
  }

  async function importConfiguration(): Promise<void> {
    if (configuration === null) {
      return;
    }
    busy = 'import';
    result = null;
    try {
      const parsed: unknown = JSON.parse(configuration);
      const imported = (await api.post<ConfigurationImport>('/configuration/import', parsed)).data;
      configuration = null;
      fileName = null;
      result = {
        step: 'configuration',
        outcomeOf: doneOf(
          () => t('result.imported'),
          () =>
            t('recovery.configuration.imported', {
              sources: i18n.plural('recovery.count.sources', imported.sources),
              targets: i18n.plural('recovery.count.targets', imported.storageTargets),
              channels: i18n.plural('recovery.count.channels', imported.notificationChannels)
            })
        )
      };
      await onchanged();
    } catch (error) {
      result = { step: 'configuration', outcomeOf: error instanceof SyntaxError ? failedOf(() => t('result.notImported'), () => t('recovery.configuration.notJson')) : errorOutcome(() => t('result.notImported'), error, t) };
    } finally {
      busy = null;
    }
  }

  async function rebuildAll(targets: readonly RecoveryTarget[]): Promise<void> {
    const enabled = targets.filter((target) => target.enabled);
    busy = 'rebuild';
    result = { step: 'catalog', outcomeOf: runningOf(() => t('recovery.catalog.rebuildingTitle'), () => i18n.plural('recovery.catalog.rebuildingText', enabled.length)) };
    progress = Object.fromEntries(enabled.map((target) => [target.id, { state: 'waiting' }]));
    let manifests = 0;
    let copies = 0;
    let rebuilt = 0;
    const failed: string[] = [];
    try {
      for (const target of enabled) {
        progress[target.id] = { state: 'running' };
        try {
          const started = (await api.post<Operation>(`/catalog/targets/${encodeURIComponent(target.id)}/rebuild`)).data;
          void data.loadOperations();
          const finished = await waitForOperation(started.id);
          void data.loadOperations();
          const result = (finished.result ?? {}) as { manifestsRead?: number; copiesCommitted?: number };
          const read = result.manifestsRead ?? 0;
          const recorded = result.copiesCommitted ?? 0;
          if (finished.state === 'succeeded') {
            manifests += read;
            copies += recorded;
            rebuilt += 1;
            progress[target.id] = { state: 'done', text: () => t('recovery.catalog.targetDone', { manifests: i18n.number(read), copies: i18n.plural('recovery.count.copies', recorded) }) };
          } else {
            const reason = finished.errorMessage ?? finished.errorCode ?? '';
            failed.push(`${target.name}: ${reason}`);
            progress[target.id] = { state: 'failed', text: () => reason };
          }
        } catch (error) {
          const reason = describeError(error, t).title;
          failed.push(`${target.name}: ${reason}`);
          progress[target.id] = { state: 'failed', text: () => reason };
        }
      }
      const done = rebuilt;
      const read = manifests;
      const recorded = copies;
      const rebuiltText = (): string => t('recovery.catalog.rebuiltAll', { targets: i18n.plural('recovery.count.targets', done), manifests: i18n.number(read), copies: i18n.plural('recovery.count.copies', recorded) });
      const failures = failed.join('; ');
      const failedText = (): string => t('recovery.catalog.rebuildFailed', { failures });
      result = {
        step: 'catalog',
        outcomeOf:
          failed.length === 0
            ? doneOf(() => t('recovery.catalog.rebuiltTitle'), rebuiltText)
            : done === 0
              ? failedOf(() => t('recovery.catalog.notRebuiltTitle'), failedText)
              : failedOf(() => t('recovery.catalog.partlyRebuiltTitle'), () => `${rebuiltText()} ${failedText()}`)
      };
      await onchanged();
    } finally {
      busy = null;
    }
  }

  function progressText(target: RecoveryTarget): string {
    if (!target.enabled) {
      return t('recovery.catalog.skipped');
    }
    const entry = progress[target.id];
    if (entry === undefined) {
      return '';
    }
    if (entry.text !== undefined) {
      return entry.text();
    }
    return entry.state === 'running' ? t('recovery.catalog.rebuilding') : t('recovery.catalog.waiting');
  }

  function stateText(id: RecoveryStepId, state: string): string {
    if (state === 'done') {
      return t('recovery.state.done');
    }
    return state === 'open' ? t('recovery.state.next') : t('recovery.state.waits', { step: stepNumber(current ?? id) });
  }
</script>

<section class="box wide" aria-label={t('recovery.title')}>
  <h2>{t('recovery.title')}{#if value !== null}<span>{current === null ? t('recovery.complete') : t('recovery.stepOf', { step: stepNumber(current), count: steps.length })}</span>{/if}</h2>
  {#if value === null}
    <StateMessage status={recovery.status} error={recovery.error} />
  {:else}
    <p class="msg">{t('recovery.intro')}</p>
    <dl class="terms sep recovery">
      {#each steps as step, index (step.id)}
        <dt aria-current={step.state === 'open' ? 'step' : undefined}>
          <span class="stack">
            <span>{index + 1}. {t(`recovery.step.${step.id}`)}</span>
            <span class={['sub', { 'tx-warn': step.state === 'open' }]}>{stateText(step.id, step.state)}</span>
          </span>
        </dt>
        <dd>
          {#if step.id === 'key'}
            {#if step.state === 'done'}
              {i18n.plural('recovery.key.done', value.keys)}
            {:else}
              <div class="stack">
                <span>{t('recovery.key.open')}</span>
                {#if step.state === 'open'}<span class="row"><a href={hrefFor({ name: 'keys' })}>{t('recovery.key.go')}</a></span>{/if}
              </div>
            {/if}
          {:else if step.id === 'configuration'}
            {#if step.state === 'done'}
              {t('recovery.configuration.done', { sources: i18n.plural('recovery.count.sources', value.sources), targets: i18n.plural('recovery.count.targets', value.targets.length) })}
            {:else if step.state === 'open'}
              <div class="stack">
                <span>{t('recovery.configuration.open')}</span>
                <input bind:this={fileInput} class="sr-only" type="file" tabindex="-1" accept=".json,application/json" aria-hidden="true" onchange={(event) => void chooseFile(event)} />
                <div class="tb">
                  <button type="button" disabled={busy !== null} aria-describedby="r-file-state" onclick={() => fileInput?.click()}>{t('recovery.configuration.choose')}</button>
                  <button type="button" class="pri" disabled={busy !== null || configuration === null} onclick={() => void importConfiguration()}>{busy === 'import' ? t('busy.importing') : t('recovery.configuration.import')}</button>
                </div>
                <span class="hint" id="r-file-state">{fileName === null ? t('recovery.configuration.noFile') : t('recovery.configuration.file', { file: fileName })}</span>
              </div>
            {:else}
              {t('recovery.configuration.later')}
            {/if}
          {:else if step.id === 'secrets'}
            {#if step.state === 'done'}
              {value.secrets.length === 0 ? t('recovery.secrets.none') : i18n.plural('recovery.secrets.done', value.secrets.length)}
            {:else if step.state === 'open'}
              <div class="stack">
                <span>{i18n.plural('recovery.secrets.open', missing.length)}</span>
                <table class="recovery-secrets">
                  <thead><tr><th scope="col">{t('recovery.secrets.owner')}</th><th scope="col">{t('recovery.secrets.kind')}</th><th scope="col">{t('recovery.secrets.field')}</th><th scope="col">{t('recovery.secrets.value')}</th></tr></thead>
                  <tbody>
                    {#each missing as secret (secretKey(secret))}
                      {const key = $derived(secretKey(secret))}
                      {const label = $derived(secretLabel(secret, storageKinds, t, i18n.has))}
                      <tr>
                        <th scope="row" class="wrap"><a href={hrefFor(ownerRoute(secret))}>{secret.ownerName}</a></th>
                        <td>{t(ownerTypeKey(secret.ownerType))}</td>
                        <td class="wrap">{label}</td>
                        <td class="wrap">
                          <div class="secret-entry">
                            {#if secretIsMultiline(secret, storageKinds)}
                              <textarea class="mono keytext" rows="3" spellcheck="false" autocomplete="off" aria-label={t('recovery.secrets.valueOf', { field: label, owner: secret.ownerName })} value={values[key] ?? ''} oninput={(event) => (values[key] = event.currentTarget.value)} disabled={busy !== null}></textarea>
                            {:else}
                              <input type="password" autocomplete="new-password" aria-label={t('recovery.secrets.valueOf', { field: label, owner: secret.ownerName })} value={values[key] ?? ''} oninput={(event) => (values[key] = event.currentTarget.value)} disabled={busy !== null} />
                            {/if}
                            <button type="button" disabled={busy !== null || (values[key] ?? '') === ''} onclick={() => { savingKey = key; void saveSecret(secret); }}>{busy === 'secret' && savingKey === key ? t('busy.saving') : t('recovery.secrets.save')}</button>
                          </div>
                        </td>
                      </tr>
                      {#if result?.row === key}<tr class="row-result"><td colspan="4"><ActionResult {outcome} tasks={false} /></td></tr>{/if}
                    {/each}
                  </tbody>
                </table>
                <span class="hint">{t('recovery.secrets.hint')}</span>
              </div>
            {:else}
              {t('recovery.secrets.later')}
            {/if}
          {:else if step.state === 'done'}
            {t('recovery.catalog.done', { copies: i18n.plural('recovery.count.copies', value.targets.reduce((sum, target) => sum + target.copies, 0)) })}
          {:else if step.state === 'open'}
            <div class="stack">
              {#if value.targets.length === 0}
                <span>{t('recovery.catalog.noTargets')}</span>
                <span class="row"><a href={hrefFor({ name: 'add-target' })}>{t('recovery.catalog.addTarget')}</a></span>
              {:else}
                <span>{t('recovery.catalog.open')}</span>
                <table class="recovery-targets">
                  <thead><tr><th scope="col">{t('recovery.catalog.target')}</th><th scope="col">{t('recovery.catalog.kind')}</th><th scope="col" class="n">{t('recovery.catalog.copies')}</th>{#if showResult}<th scope="col">{t('recovery.catalog.result')}</th>{/if}</tr></thead>
                  <tbody>
                    {#each value.targets as target (target.id)}
                      <tr>
                        <th scope="row" class="wrap"><a href={hrefFor({ name: 'target', id: target.id })}>{target.name}</a></th>
                        <td class="mono">{target.kind}</td>
                        <td class="n">{i18n.number(target.copies)}</td>
                        {#if showResult}<td class={['wrap', { 'tx-warn': progress[target.id]?.state === 'failed', sub: !target.enabled }]}>{progressText(target)}</td>{/if}
                      </tr>
                    {/each}
                  </tbody>
                </table>
                <div class="tb"><button type="button" class="pri" disabled={busy !== null || !value.targets.some((target) => target.enabled)} onclick={() => void rebuildAll(value.targets)}>{busy === 'rebuild' ? t('recovery.catalog.rebuildingTitle') : t('recovery.catalog.rebuildAll')}</button></div>
                <span class="hint">{t('recovery.catalog.hint')}</span>
              {/if}
            </div>
          {:else}
            {t('recovery.catalog.later')}
          {/if}
          {#if result !== null && result.step === step.id && result.row === undefined}<ActionResult {outcome} tasks={step.id === 'catalog'} />{/if}
        </dd>
      {/each}
    </dl>
  {/if}
</section>
