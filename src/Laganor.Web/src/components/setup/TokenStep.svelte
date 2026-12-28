<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import { ApiError } from '../../lib/api/client';
  import { describeError } from '../../lib/errors';
  import { t } from '../../lib/i18n.svelte';
  import type { WizardState } from '../../lib/wizard.svelte';
  import MonoText from '../MonoText.svelte';

  interface Props {
    wizard: WizardState;
  }

  let { wizard }: Props = $props();

  let failure = $state<string | null>(null);
  let checked = '';

  const done = $derived(wizard.progress !== null);
  const boxState = $derived(wizard.stepState(1));
  const status = $derived(wizard.status);

  const resultText = $derived.by(() => {
    if (done) {
      return t('wizard.token.used');
    }
    switch (wizard.tokenState) {
      case 'accepted':
        return t('wizard.token.accepted');
      case 'rejected':
        return failure ?? t('wizard.token.rejected');
      case 'checking':
        return t('wizard.token.checking');
      default:
        return t('wizard.token.pending');
    }
  });

  const typingPause = 700;
  let pending: ReturnType<typeof setTimeout> | undefined;

  async function check(): Promise<void> {
    const token = wizard.token.trim();
    if (done || token === '' || (token === checked && wizard.tokenState !== 'pending')) {
      return;
    }
    checked = token;
    wizard.tokenState = 'checking';
    failure = null;
    try {
      await api.post('/setup/token-check', { token });
      if (wizard.token.trim() === token) {
        wizard.tokenState = 'accepted';
      }
    } catch (error) {
      wizard.tokenState = 'rejected';
      failure = error instanceof ApiError && error.code === 'setup.token-invalid' ? t('wizard.token.rejected') : describeError(error, t).title;
    }
  }

  function onInput(): void {
    if (wizard.tokenState !== 'checking') {
      wizard.tokenState = 'pending';
    }
    if (pending !== undefined) {
      clearTimeout(pending);
      pending = undefined;
    }
    const token = wizard.token.trim();
    if (token.startsWith('lgs_') && token.length >= 40) {
      pending = setTimeout(() => {
        pending = undefined;
        void check();
      }, typingPause);
    }
  }

  function onKey(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      void check();
    }
  }
</script>

<section class="box" id="step-1" aria-label={t('wizard.token.label')}>
  <h2>{t('wizard.token.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <p class="msg">{t('wizard.token.text')}</p>
  <div class="f sep">
    {#if status?.tokenFile}
      <span>{t('wizard.token.file')}</span>
      {#if status.tokenFileAbsolute}<span class="value mono path">{status.tokenFile}</span>{:else}<span class="value"><MonoText template={t('wizard.token.fileInDataDirectory')} values={{ path: status.tokenFile }} /></span>{/if}
    {/if}
    {#if status !== null && !status.tokenFileAbsolute && !done}
      <span>{t('wizard.token.show')}</span>
      <span class="value mono">{status.tokenCommand}</span>
    {/if}
    <label for="w-tok">{t('wizard.token.input')}</label>
    <div class="row">
      <input
        id="w-tok"
        type="password"
        class="mono grow"
        autocomplete="off"
        spellcheck="false"
        disabled={done}
        aria-describedby="w-tok-result"
        aria-invalid={wizard.tokenState === 'rejected'}
        bind:value={wizard.token}
        oninput={onInput}
        onchange={() => void check()}
        onkeydown={onKey} />
      {#if !done}<div class="tb"><button type="button" onclick={() => void check()} disabled={wizard.token.trim() === '' || wizard.tokenState === 'checking'}>{t('wizard.token.check')}</button></div>{/if}
    </div>
    <span>{t('wizard.token.result')}</span>
    <span id="w-tok-result" class={['value', { bad: wizard.tokenState === 'rejected' && !done }]} role="status">{resultText}</span>
  </div>
</section>
