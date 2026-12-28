<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { SecuritySettings, SignInRulesImpact, SsoSettings } from '../../lib/api/types';
  import { describeError, errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { hrefFor } from '../../lib/router.svelte';
  import { issuesFromError, type FieldIssue } from '../../lib/setup';
  import { afterAdministratorSwitch, connected, keepsAdministrators, peopleReady } from '../../lib/sso';
  import {
    absoluteChoices,
    durationText,
    idleChoices,
    impactSentences,
    lockoutChoices,
    lockoutKey,
    lockoutText,
    passwordChoices,
    rulesFrom,
    tokenLifeChoices,
    tokenLifeText,
    withCurrentValue
  } from '../../lib/users';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: UsersPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const saved = $derived(page.security.data === null ? null : rulesFrom(page.security.data.value));
  const ssoSaved = $derived(page.sso.data);
  const ssoReady = $derived(ssoSaved !== null && connected(ssoSaved) && peopleReady(ssoSaved));
  let sso = $state<{ enabled: boolean; passwordSignIn: string } | null>(null);
  let ssoVersion = -1;

  $effect(() => {
    const current = page.sso.data;
    if (current !== null && current.version !== ssoVersion) {
      untrack(() => {
        ssoVersion = current.version;
        sso = { enabled: current.enabled, passwordSignIn: current.passwordSignIn };
      });
    }
  });

  const ssoDirty = $derived(sso !== null && ssoSaved !== null && (sso.enabled !== ssoSaved.enabled || sso.passwordSignIn !== ssoSaved.passwordSignIn));
  const ssoChanges = $derived.by(() => {
    if (sso === null || ssoSaved === null) {
      return [];
    }
    const lines: string[] = [];
    if (sso.enabled !== ssoSaved.enabled) {
      lines.push(sso.enabled ? t('users.rules.change.ssoOn', { provider: ssoSaved.displayName }) : t('users.rules.change.ssoOff'));
    }
    if (sso.passwordSignIn !== ssoSaved.passwordSignIn) {
      lines.push(t(`users.rules.change.password.${sso.passwordSignIn}`));
    }
    return lines;
  });

  let form = $state<ReturnType<typeof rulesFrom> | null>(null);
  let baseVersion = -1;
  let impact = $state<SignInRulesImpact | null>(null);
  let evaluating = $state(false);
  let busy = $state(false);
  let failure = $state<string | null>(null);
  let saveOf = $state<OutcomeOf | null>(null);
  const saveOutcome = $derived(saveOf === null ? null : saveOf());
  let issues = $state<FieldIssue[]>([]);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let sequence = 0;

  $effect(() => {
    const security = page.security.data;
    if (security !== null && security.version !== baseVersion) {
      untrack(() => {
        baseVersion = security.version;
        form = rulesFrom(security.value);
        impact = null;
      });
    }
  });

  const rulesDirty = $derived(form !== null && saved !== null && JSON.stringify(form) !== JSON.stringify(saved));
  const dirty = $derived(rulesDirty || ssoDirty);
  const lockout = $derived(form === null ? null : { threshold: form.lockoutThreshold, baseSeconds: form.lockoutBaseSeconds, maxSeconds: form.lockoutMaxSeconds });
  const sentences = $derived(impact === null ? [] : impactSentences(impact, kit));

  function update(change: Partial<NonNullable<typeof form>>): void {
    if (form === null) {
      return;
    }
    form = { ...form, ...change };
    saveOf = null;
    failure = null;
    issues = [];
    if (form.sessionAbsoluteTimeoutMinutes < form.sessionIdleTimeoutMinutes) {
      form = { ...form, sessionAbsoluteTimeoutMinutes: form.sessionIdleTimeoutMinutes };
    }
    schedule();
  }

  function updateSso(change: Partial<{ enabled: boolean; passwordSignIn: string }>): void {
    if (sso === null) {
      return;
    }
    sso = { ...sso, ...change };
    saveOf = null;
    failure = null;
  }

  function schedule(): void {
    if (timer !== null) {
      clearTimeout(timer);
    }
    if (!rulesDirty) {
      impact = null;
      evaluating = false;
      return;
    }
    evaluating = true;
    timer = setTimeout(() => void evaluate(), 300);
  }

  async function evaluate(): Promise<void> {
    if (form === null) {
      return;
    }
    const current = ++sequence;
    try {
      const result = (await api.post<SignInRulesImpact>('/administration/sign-in-rules/impact', form)).data;
      if (current === sequence) {
        impact = result;
      }
    } catch (error) {
      if (current === sequence) {
        issues = issuesFromError(error);
        failure = issues.length > 0 ? issues.map((issue) => issue.text).join(' ') : describeError(error, t).title;
      }
    } finally {
      if (current === sequence) {
        evaluating = false;
      }
    }
  }

  async function save(): Promise<void> {
    const security = page.security.data;
    if (form === null || security === null) {
      return;
    }
    busy = true;
    failure = null;
    saveOf = null;
    try {
      if (rulesDirty) {
        await api.put<SecuritySettings>('/settings/security', form, { ifMatch: security.version });
      }
      if (ssoDirty && sso !== null && ssoSaved !== null) {
        await api.put<SsoSettings>('/settings/sso', { enabled: sso.enabled, passwordSignIn: sso.passwordSignIn }, { ifMatch: ssoSaved.version });
      }
      const summary = sentences.map((sentence) => sentence.text).join(' ');
      saveOf = doneOf(() => t('result.saved'), () => (summary === '' ? t('users.rules.saved') : `${t('users.rules.saved')} ${summary}`));
      impact = null;
      await Promise.all([page.loadSecurity(), page.loadSso()]);
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error);
      const found = issues.map((issue) => issue.text).join(' ');
      saveOf = issues.length > 0 ? failedOf(() => t('result.notSaved'), () => found) : errorOutcome(() => t('result.notSaved'), error, t);
    } finally {
      busy = false;
    }
  }

  function discard(): void {
    if (ssoSaved !== null) {
      sso = { enabled: ssoSaved.enabled, passwordSignIn: ssoSaved.passwordSignIn };
    }
    if (saved !== null) {
      form = { ...saved };
      impact = null;
      failure = null;
      saveOf = null;
    }
  }

  onDestroy(() => {
    if (timer !== null) {
      clearTimeout(timer);
    }
  });
</script>

<section class="box" aria-label={t('users.rules.title')}>
  <h2>{t('users.rules.title')}</h2>
  {#if form === null || lockout === null}
    <StateMessage status={page.security.status} error={page.security.error} />
  {:else}
    <div class="swl">
      <label>
        <span class="stack">
          <span>{t('users.rules.secondStep')}</span>
          <span class="hint">{form.requireSecondFactor ? t('users.rules.secondStepOn') : t('users.rules.secondStepOff')}</span>
        </span>
        <input type="checkbox" role="switch" class="sw" checked={form.requireSecondFactor} disabled={busy} onchange={(event) => update({ requireSecondFactor: event.currentTarget.checked })} />
      </label>
      {#if sso !== null}
        <label>
          <span class="stack">
            <span>{t('users.rules.sso')}</span>
            <span class="hint">{!ssoReady ? t('users.rules.ssoNotSetUp') : sso.enabled ? t('users.rules.ssoOn', { provider: ssoSaved?.displayName ?? '' }) : t('users.rules.ssoOff')}</span>
          </span>
          <input type="checkbox" role="switch" class="sw" checked={sso.enabled} disabled={busy || (!ssoReady && !sso.enabled)} onchange={(event) => updateSso({ enabled: event.currentTarget.checked })} />
        </label>
        <label>
          <span class="stack">
            <span>{t('users.rules.keepAdministrators')}</span>
            <span class="hint">{sso.enabled ? t(`users.rules.password.${sso.passwordSignIn}`) : t('users.rules.keepAdministratorsOff')}</span>
          </span>
          <input type="checkbox" role="switch" class="sw" checked={keepsAdministrators(sso.passwordSignIn)} disabled={busy || !sso.enabled} onchange={(event) => updateSso({ passwordSignIn: afterAdministratorSwitch(sso!.passwordSignIn, event.currentTarget.checked) })} />
        </label>
      {/if}
    </div>
    <div class="f sep">
      <label for="u-lock">{t('users.rules.lockout')}</label>
      <div class="stack stacked">
        <select id="u-lock" class="fit" value={lockoutKey(lockout)} disabled={busy} onchange={(event) => { const [threshold, base, max] = event.currentTarget.value.split('/').map(Number); update({ lockoutThreshold: threshold ?? 5, lockoutBaseSeconds: base ?? 60, lockoutMaxSeconds: max ?? 900 }); }}>
          {#each lockoutChoices(lockout) as choice (lockoutKey(choice))}<option value={lockoutKey(choice)}>{lockoutText(choice, kit)}</option>{/each}
        </select>
        <span class="hint">{t('users.rules.lockoutHint')}</span>
      </div>
      <label for="u-idle">{t('users.rules.idle')}</label>
      <div class="stack">
        <select id="u-idle" class="fit" value={form.sessionIdleTimeoutMinutes} disabled={busy} onchange={(event) => update({ sessionIdleTimeoutMinutes: Number(event.currentTarget.value) })}>
          {#each withCurrentValue(idleChoices, form.sessionIdleTimeoutMinutes) as choice (choice)}<option value={choice}>{durationText(choice * 60, kit)}</option>{/each}
        </select>
      </div>
      <label for="u-abs">{t('users.rules.absolute')}</label>
      <div class="stack">
        <select id="u-abs" class="fit" value={form.sessionAbsoluteTimeoutMinutes} disabled={busy} onchange={(event) => update({ sessionAbsoluteTimeoutMinutes: Number(event.currentTarget.value) })}>
          {#each withCurrentValue(absoluteChoices, form.sessionAbsoluteTimeoutMinutes).filter((choice) => choice >= form!.sessionIdleTimeoutMinutes) as choice (choice)}<option value={choice}>{durationText(choice * 60, kit)}</option>{/each}
        </select>
        <span class="hint">{t('users.rules.absoluteHint')}</span>
      </div>
      <label for="u-pw">{t('users.rules.password')}</label>
      <div class="stack">
        <select id="u-pw" class="fit" value={form.minimumPasswordLength} disabled={busy} onchange={(event) => update({ minimumPasswordLength: Number(event.currentTarget.value) })}>
          {#each withCurrentValue(passwordChoices, form.minimumPasswordLength) as choice (choice)}<option value={choice}>{i18n.plural('users.rules.characters', choice)}</option>{/each}
        </select>
        <span class="hint">{t('users.rules.passwordHint')}</span>
      </div>
      <label for="u-tok">{t('users.rules.token')}</label>
      <div class="stack">
        <select id="u-tok" class="fit" value={form.apiTokenMaxLifetimeDays === null ? 'none' : String(form.apiTokenMaxLifetimeDays)} disabled={busy} onchange={(event) => update({ apiTokenMaxLifetimeDays: event.currentTarget.value === 'none' ? null : Number(event.currentTarget.value) })}>
          {#each withCurrentValue(tokenLifeChoices, form.apiTokenMaxLifetimeDays) as choice (choice ?? 'none')}<option value={choice === null ? 'none' : String(choice)}>{tokenLifeText(choice, kit)}</option>{/each}
        </select>
        <span class="hint">{t('users.rules.tokenHint')}</span>
      </div>
    </div>
    <div class="status-panel">
      {#if dirty}
        <div class="stack" role="status" aria-live="polite">
          <strong class="value">{t('users.rules.whatChanges')}</strong>
          {#if evaluating}
            <span class="hint">{t('users.rules.evaluating')}</span>
          {:else}
            {#each sentences as sentence, index (index)}<span class={{ 'tx-warn': sentence.tone === 'warn' }}>{sentence.text}</span>{/each}
            {#each ssoChanges as line, index (index)}<span>{line}</span>{/each}
          {/if}
          <span class="hint">{t('users.rules.notSaved')}</span>
        </div>
      {/if}
      {#if failure !== null}<p class="msg err" role="alert">{failure}</p>{/if}
      <div class="tb">
        <button type="button" class="pri" disabled={busy || !dirty || evaluating} onclick={() => void save()}>{busy ? t('busy.saving') : t('users.rules.save')}</button>
        <button type="button" disabled={busy || !dirty} onclick={discard}>{t('users.rules.discard')}</button>
        <a class="button-link" href={hrefFor({ name: 'users', tab: 'sso' })}>{t('users.rules.setUpSso')}</a>
      </div>
      <ActionResult outcome={saveOutcome} tasks={false} />
    </div>
  {/if}
</section>
