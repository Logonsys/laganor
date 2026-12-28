<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import type { SetupProgress } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { saveText } from '../../lib/download';
  import { formatBytes } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { downloadName, openStepsSummary } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';
  import MonoText from '../MonoText.svelte';

  interface Props {
    wizard: WizardState;
    onfinished: (progress: SetupProgress) => Promise<void>;
  }

  let { wizard, onfinished }: Props = $props();

  let busy = $state(false);
  let failure = $state<string | null>(null);

  const progress = $derived(wizard.progress);
  const system = $derived(wizard.system);
  const open = $derived(progress === null ? wizard.steps.filter((step) => step.number < 7 && step.state !== 'done').map((step) => step.number) : progress.openSteps);
  const summary = $derived(openStepsSummary(open, t));

  const escrow = $derived.by(() => {
    if (progress === null || progress.keyId === null) {
      return { text: t('wizard.finish.escrowNone'), warn: true };
    }
    if (progress.escrowConfirmed) {
      return { text: t('wizard.finish.escrowConfirmed'), warn: false };
    }
    if (progress.escrowSkipped) {
      return { text: t('wizard.finish.escrowSkipped'), warn: true };
    }
    return { text: progress.escrowExported ? t('wizard.finish.escrowExported') : t('wizard.finish.escrowNone'), warn: true };
  });

  const privateText = $derived.by(() => {
    if (system === null) {
      return null;
    }
    if (!system.dataDirectory.private.ok) {
      return { template: t('wizard.finish.privateOpen'), warn: true };
    }
    return { template: system.operatingSystem === 'windows' ? t('wizard.finish.privateWindows') : t('wizard.finish.privateUnix'), warn: false };
  });

  async function finish(): Promise<void> {
    if (progress === null) {
      return;
    }
    busy = true;
    failure = null;
    try {
      const finished = (await api.post<SetupProgress>('/setup/finish', undefined, { ifMatch: progress.version })).data;
      wizard.progress = finished;
      await onfinished(finished);
    } catch (error) {
      failure = describeError(error, t).title;
      await wizard.refresh();
    } finally {
      busy = false;
    }
  }

  async function downloadConfiguration(): Promise<void> {
    failure = null;
    try {
      const text = (await api.get<string>('/configuration/export', { text: true })).data;
      saveText(downloadName('laganor-configuration', 'json'), text);
    } catch (error) {
      failure = describeError(error, t).title;
    }
  }
</script>

<section class="box wide" id="step-7" aria-label={t('wizard.finish.label')}>
  <h2>{t('wizard.finish.title')}</h2>
  <dl>
    <dt>{t('wizard.finish.administrator')}</dt>
    <dd>{#if progress !== null}<span class="mono">{progress.administrator}</span>{:else}{t('wizard.finish.notCreated')}{/if}</dd>
    <dt>{t('wizard.finish.key')}</dt>
    <dd>{#if progress?.keyId}<MonoText template={t(progress.keyOrigin === 'imported' ? 'wizard.finish.keyImported' : 'wizard.finish.keyNew')} values={{ id: progress.keyId }} />{:else}{t('wizard.finish.notCreated')}{/if}</dd>
    <dt>{t('wizard.finish.escrow')}</dt>
    <dd class={{ warn: escrow.warn }}>{escrow.text}</dd>
    <dt>{t('wizard.finish.console')}</dt>
    <dd>{#if progress?.networkConfirmed}<span class="mono">{progress.consoleUrl}</span>{:else}{t('wizard.finish.consoleNone')}{/if}</dd>
    <dt>{t('wizard.finish.data')}</dt>
    <dd>
      {#if system !== null}
        <MonoText
          template={system.dataDirectory.freeBytes === null ? t('wizard.finish.dataFreeUnknown') : t('wizard.finish.dataFree')}
          values={{ root: system.dataDirectory.root, free: formatBytes(system.dataDirectory.freeBytes ?? 0, i18n.language) }} />
        {#if privateText !== null}<span class={{ warn: privateText.warn }}><MonoText template={privateText.template} values={{ private: 'private' }} /></span>{/if}
      {:else}
        {t('wizard.time.afterAdmin')}
      {/if}
    </dd>
    <dt>{t('wizard.finish.sent')}</dt>
    <dd>{t('wizard.finish.nothingSent')}</dd>
  </dl>
  {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
  <div class="tb pad sep">
    <button type="button" class="pri" disabled={busy || progress === null || !progress.canFinish} aria-describedby="w-finish-text" onclick={() => void finish()}>{t('wizard.finish.finish')}</button>
    <button type="button" disabled={progress === null} onclick={() => void downloadConfiguration()}>{t('wizard.finish.download')}</button>
    <span class="hint inline" id="w-finish-text">{summary}</span>
  </div>
</section>
