<script lang="ts">
  import { onMount, tick } from 'svelte';
  import Clock from '../components/Clock.svelte';
  import Mark from '../components/Mark.svelte';
  import MonoText from '../components/MonoText.svelte';
  import Preferences from '../components/Preferences.svelte';
  import AdministratorStep from '../components/setup/AdministratorStep.svelte';
  import EscrowStep from '../components/setup/EscrowStep.svelte';
  import FinishStep from '../components/setup/FinishStep.svelte';
  import KeyStep from '../components/setup/KeyStep.svelte';
  import NetworkStep from '../components/setup/NetworkStep.svelte';
  import TimeStep from '../components/setup/TimeStep.svelte';
  import TokenStep from '../components/setup/TokenStep.svelte';
  import { session, setup } from '../lib/app.svelte';
  import type { SetupProgress } from '../lib/api/types';
  import { displayVersion } from '../lib/display';
  import { describeError } from '../lib/errors';
  import { t } from '../lib/i18n.svelte';
  import { paths, router } from '../lib/router.svelte';
  import { backTarget, continueTarget, isReachable, parseStepParameter, resolveStep } from '../lib/setup';
  import { WizardState } from '../lib/wizard.svelte';

  const wizard = new WizardState();
  let failure = $state<string | null>(null);
  let ready = $state(false);
  let heading = $state<HTMLHeadingElement | null>(null);
  let continueButton = $state<HTMLButtonElement | null>(null);

  const hostName = $derived(wizard.status?.hostName ?? '');
  const version = $derived(wizard.status === null ? null : displayVersion(wizard.status.version));
  const count = $derived(wizard.steps.length);
  const requested = $derived(parseStepParameter(router.location.includes('?') ? router.location.slice(router.location.indexOf('?')) : ''));
  const shown = $derived(resolveStep(wizard.steps, requested));
  const shownStep = $derived(wizard.steps.find((step) => step.number === shown) ?? wizard.steps[0]);
  const shownKey = $derived(shownStep?.key ?? 'token');
  const shownDone = $derived(shownStep?.state === 'done');
  const next = $derived(continueTarget(wizard.steps, shown));
  const previous = $derived(backTarget(wizard.steps, shown));
  const nextKey = $derived(next === null ? null : (wizard.steps.find((step) => step.number === next)?.key ?? null));
  const stepName = (key: string): string => t(`wizard.step.${key}`);

  const outcome = $derived.by((): { template: string; values: Record<string, string> } | null => {
    if (!shownDone) {
      return null;
    }
    const progress = wizard.progress;
    switch (shown) {
      case 1:
        return { template: progress === null ? t('wizard.outcome.token') : t('wizard.outcome.tokenUsed'), values: {} };
      case 2:
        return progress === null
          ? null
          : { template: progress.authenticatorRequested ? t('wizard.outcome.administratorApp') : t('wizard.outcome.administrator'), values: { user: progress.administrator ?? '' } };
      case 3:
        return progress === null ? null : { template: t('wizard.outcome.time'), values: { zone: progress.timeZone } };
      case 4:
        return progress?.keyId ? { template: progress.keyOrigin === 'imported' ? t('wizard.outcome.keyImported') : t('wizard.outcome.keyCreated'), values: { id: progress.keyId } } : null;
      case 5:
        return progress === null ? null : { template: progress.escrowConfirmed ? t('wizard.outcome.escrowConfirmed') : t('wizard.outcome.escrowSkipped'), values: { id: progress.keyId ?? '' } };
      case 6:
        return progress === null ? null : { template: t('wizard.outcome.network'), values: { url: progress.consoleUrl } };
      default:
        return null;
    }
  });

  const stepHref = (number: number): string => `${paths.setup}?step=${number}`;

  async function load(): Promise<void> {
    failure = null;
    try {
      await wizard.loadStatus();
      if (wizard.status?.setupRequired === false && session.me !== null) {
        await wizard.refresh();
      }
    } catch (error) {
      failure = describeError(error, t).title;
    }
    if (router.route.name === 'setup') {
      router.navigate(stepHref(wizard.current), { replace: true });
    }
    ready = true;
  }

  async function created(): Promise<void> {
    await wizard.loadStatus();
    await wizard.refresh();
  }

  async function finished(progress: SetupProgress): Promise<void> {
    setup.markFinished();
    router.navigate(progress.authenticatorRequested ? paths.authenticator : paths.host, { replace: true });
  }

  function go(event: MouseEvent, number: number | null): void {
    event.preventDefault();
    if (number !== null && number !== shown) {
      router.navigate(stepHref(number));
    }
  }

  let lastShown = 0;
  let lastDone = false;

  $effect(() => {
    const number = shown;
    const done = shownDone;
    if (!ready) {
      return;
    }
    if (lastShown !== 0 && number !== lastShown) {
      void tick().then(() => heading?.focus());
    } else if (number === lastShown && done && !lastDone && number < count) {
      void tick().then(() => continueButton?.focus());
    }
    lastShown = number;
    lastDone = done;
  });

  $effect(() => {
    if (ready && requested !== shown && router.route.name === 'setup') {
      router.navigate(stepHref(shown), { replace: true });
    }
  });

  onMount(() => {
    void load();
  });
</script>

<svelte:head>
  <title>{ready ? `${stepName(shownKey)} - ` : ''}{t('wizard.title')} - Laganor</title>
</svelte:head>

<div class="app">
  <a class="skip" href="#main">{t('shell.skip')}</a>
  <header class="bar">
    <Mark href={paths.setup} />
    {#if version !== null}<span class="mono ver">{version}</span>{/if}
    <span class="fill">{t('setup.bar')}</span>
    {#if hostName !== ''}<span class="mono host">{hostName}</span>{/if}
  </header>
  <div class="work guided">
    <nav class="tree steps" aria-label={t('wizard.steps')}>
      <div class="steps-head">
        <span class="steps-title">{t('wizard.title')}</span>
        <span class="steps-desc">{t('wizard.description')}</span>
      </div>
      <p class="steps-line mono">{t('wizard.stepLine', { number: shown, count, step: stepName(shownKey) })}</p>
      <ol>
        {#each wizard.steps as step (step.number)}
          {const reachable = $derived(isReachable(wizard.steps, step.number))}
          {const current = $derived(ready && shown === step.number)}
          <li>
            {#if reachable}
              <a href={stepHref(step.number)} class="lv0" aria-current={current ? 'step' : undefined} onclick={(event) => go(event, step.number)}>
                <span class="mono num">{step.number}</span>
                <span class={['lbl', { cur: current }]}>{stepName(step.key)}</span>
                {#if step.number < 7}<span class={['meta', { 'tx-warn': step.state === 'open' }]}>{t(`wizard.state.${step.state}`)}</span>{/if}
              </a>
            {:else}
              <span class="lv0 off" aria-disabled="true">
                <span class="mono num">{step.number}</span>
                <span class="lbl">{stepName(step.key)}</span>
                {#if step.number < 7}<span class="meta">{t('wizard.state.not-started')}</span>{/if}
              </span>
            {/if}
          </li>
        {/each}
      </ol>
    </nav>
    <main class="pane" id="main" tabindex="-1">
      <div class="guide">
        {#if failure !== null}<p class="msg err guide-error" role="alert">{failure}</p>{/if}
        <div class="guide-head" hidden={!ready}>
          <span class="mono guide-count"><span>{t('wizard.stepOf', { number: shown, count })}</span>{#if shownStep !== undefined && shown < count}<span class={['guide-state', { 'tx-warn': shownStep.state === 'open' }]}>{t(`wizard.state.${shownStep.state}`)}</span>{/if}</span>
          <h1 bind:this={heading} tabindex="-1">{t(`wizard.heading.${shownKey}`)}</h1>
          <p class="guide-intro">{t(`wizard.intro.${shownKey}`)}</p>
        </div>
        <form class="guide-steps" aria-label={t('wizard.form')} novalidate onsubmit={(event) => event.preventDefault()}>
          <div hidden={!ready || shown !== 1}><TokenStep {wizard} /></div>
          <div hidden={!ready || shown !== 2}><AdministratorStep {wizard} oncreated={created} /></div>
          <div hidden={!ready || shown !== 3}><TimeStep {wizard} /></div>
          <div hidden={!ready || shown !== 4}><KeyStep {wizard} /></div>
          <div hidden={!ready || shown !== 5}><EscrowStep {wizard} /></div>
          <div hidden={!ready || shown !== 6}><NetworkStep {wizard} /></div>
          <div hidden={!ready || shown !== 7}><FinishStep {wizard} onfinished={finished} /></div>
        </form>
        <div class="guide-foot" hidden={!ready}>
          <p class="guide-outcome" role="status">{#if outcome !== null}<MonoText template={outcome.template} values={outcome.values} />{/if}</p>
          <div class="tb guide-nav">
            {#if previous !== null}<button type="button" onclick={(event) => go(event, previous)}>{t('wizard.back')}</button>{/if}
            {#if next !== null && nextKey !== null}
              <button type="button" class="pri" bind:this={continueButton} disabled={!shownDone} onclick={(event) => go(event, next)}>{t('wizard.continue', { step: stepName(nextKey) })}</button>
            {/if}
          </div>
        </div>
      </div>
    </main>
  </div>
  <footer class="sbar mono">
    <span>{wizard.progress === null ? t('setup.status') : t('wizard.status.signedIn')}</span>
    <span class="grow"></span>
    <Clock />
    <Preferences />
  </footer>
</div>
