<script lang="ts">
  import { untrack } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { Role, SsoSettings, SsoTest } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { choiceOf, referenceRequest, type SecretChoice as Choice } from '../../lib/secretSources';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import {
    connectionRequest,
    formOf,
    mappingIssues,
    passwordModes,
    peopleIssue,
    peopleRequest,
    roleSources,
    secretIsSet,
    ssoSteps,
    stepStates,
    switchRequest,
    type SsoForm,
    type SsoStepId
  } from '../../lib/sso';
  import { roles } from '../../lib/users';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import Segmented from '../Segmented.svelte';
  import SecretChoice from '../secrets/SecretChoice.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: UsersPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const settings = $derived(page.sso.data);
  let form = $state<SsoForm | null>(null);
  let choice = $state<Choice>(choiceOf(null));
  let baseVersion = -1;
  let registered = $state(false);
  let editing = $state<SsoStepId | null>(null);
  let busy = $state(false);
  let testing = $state(false);
  let test = $state<SsoTest | null>(null);
  let testedFor = $state<string | null>(null);
  let stepResult = $state<{ step: SsoStepId; outcomeOf: OutcomeOf } | null>(null);
  const stepOutcome = $derived(stepResult === null ? null : stepResult.outcomeOf());
  let testOf = $state<OutcomeOf | null>(null);
  const testOutcome = $derived(testOf === null ? null : testOf());
  let issues = $state<FieldIssue[]>([]);
  let copied = $state<string | null>(null);
  let showClaims = $state(false);

  $effect(() => {
    const current = page.sso.data;
    if (current !== null && current.version !== baseVersion) {
      untrack(() => {
        baseVersion = current.version;
        form = formOf(current);
        choice = choiceOf(current.secrets[0]?.reference);
      });
    }
  });

  const states = $derived(settings === null ? null : stepStates(settings, registered));
  const shown = $derived.by((): SsoStepId | null => {
    if (states === null) {
      return null;
    }
    return editing ?? ssoSteps.find((step) => states[step] === 'open') ?? null;
  });
  const openCount = $derived(states === null ? 0 : ssoSteps.filter((step) => states[step] !== 'done').length);
  const connectionKey = $derived(form === null ? '' : `${form.issuer.trim()}|${form.clientId.trim()}`);
  const tested = $derived(test !== null && test.ok && testedFor === connectionKey);
  const mappingProblems = $derived(form === null ? [] : mappingIssues(form.mappings));
  const peopleProblem = $derived(form === null ? null : peopleIssue(form));
  const roleOptions = $derived(roles.map((role) => ({ value: role, label: t(`role.${role}`) })));

  function stepNumber(step: SsoStepId): number {
    return ssoSteps.indexOf(step) + 1;
  }

  function reset(): void {
    stepResult = null;
    issues = [];
  }

  function change(update: Partial<SsoForm>): void {
    if (form !== null) {
      form = { ...form, ...update };
      testOf = null;
      reset();
    }
  }

  async function copy(text: string, key: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      copied = key;
      setTimeout(() => (copied = null), 2000);
    } catch {
      copied = null;
    }
  }

  async function runTest(): Promise<void> {
    if (form === null) {
      return;
    }
    reset();
    testing = true;
    test = null;
    testOf = null;
    const key = connectionKey;
    try {
      const result = (await api.post<SsoTest>('/settings/sso/test', { issuer: form.issuer.trim(), clientId: form.clientId.trim() })).data;
      test = result;
      testedFor = key;
      const fix = result.errorFix ?? null;
      testOf = result.ok
        ? doneOf(() => t('sso.connect.tested'), () => i18n.plural('sso.connect.testedDetail', result.signingKeys ?? 0, { issuer: result.issuer ?? '' }))
        : failedOf(() => t('sso.connect.notTested'), () => result.errorMessage ?? result.errorCode ?? '', fix === null ? null : () => fix, result.errorCode ?? null);
    } catch (error) {
      issues = issuesFromError(error);
      testOf = issues.length > 0 ? failedOf(() => t('sso.connect.notTested'), () => t('result.fixFields')) : errorOutcome(() => t('sso.connect.notTested'), error, t);
    } finally {
      testing = false;
    }
  }

  async function save(step: SsoStepId): Promise<void> {
    if (form === null || settings === null) {
      return;
    }
    reset();
    const request =
      step === 'connect'
        ? { ...connectionRequest(form), ...(choice.mode === 'external' ? { secretReferences: { 'client-secret': referenceRequest(choice)! } } : {}) }
        : step === 'people'
          ? peopleRequest(form)
          : switchRequest(form);
    if (step === 'connect' && choice.mode === 'external') {
      delete request.secrets;
    }
    busy = true;
    try {
      await api.put<SsoSettings>('/settings/sso', request, { ifMatch: settings.version });
      if (form !== null) {
        form = { ...form, clientSecret: '' };
      }
      editing = null;
      stepResult = { step, outcomeOf: doneOf(() => t('result.saved'), () => t(`sso.saved.${step}`)) };
      await page.loadSso();
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error);
      stepResult = { step, outcomeOf: issues.length > 0 ? failedOf(() => t('result.notSaved'), () => t('result.fixFields')) : errorOutcome(() => t('result.notSaved'), error, t) };
    } finally {
      busy = false;
    }
  }

  function addMapping(): void {
    if (form !== null) {
      change({ mappings: [...form.mappings, { group: '', role: 'viewer' }] });
    }
  }

  function setMapping(index: number, update: Partial<{ group: string; role: Role }>): void {
    if (form !== null) {
      change({ mappings: form.mappings.map((mapping, position) => (position === index ? { ...mapping, ...update } : mapping)) });
    }
  }

  function removeMapping(index: number): void {
    if (form !== null) {
      change({ mappings: form.mappings.filter((_, position) => position !== index) });
    }
  }

  function summary(step: SsoStepId, value: SsoSettings): string {
    switch (step) {
      case 'register':
        return t('sso.register.done');
      case 'connect':
        return t('sso.connect.done', { issuer: value.issuer, client: value.clientId, secret: secretIsSet(value) ? t('sso.connect.secretSet') : t('sso.connect.noSecret') });
      case 'people':
        return value.roleSource === 'provider'
          ? i18n.plural('sso.people.doneProvider', value.roleMappings.length)
          : i18n.plural('sso.people.doneLaganor', value.roleMappings.length, { role: value.defaultRole == null ? t('sso.people.noDefault') : t(`role.${value.defaultRole}`) });
      default:
        return t('sso.switch.done', { name: value.displayName, password: t(`sso.password.${value.passwordSignIn}`) });
    }
  }
</script>

<section class="box wide" aria-label={t('sso.title')}>
  <h2>{t('sso.title')}{#if states !== null}<span>{openCount === 0 ? t('sso.complete') : t('sso.stepOf', { step: stepNumber(shown ?? 'switch'), count: ssoSteps.length })}</span>{/if}</h2>
  {#if settings === null || form === null || states === null}
    <StateMessage status={page.sso.status} error={page.sso.error} />
  {:else}
    <p class="msg">{t('sso.intro')}</p>
    <dl class="terms sep recovery sso">
      {#each ssoSteps as step, index (step)}
        {const state = $derived(editing === step ? 'open' : states[step])}
        <dt aria-current={shown === step ? 'step' : undefined}>
          <span class="stack">
            <span>{index + 1}. {t(`sso.step.${step}`)}</span>
            <span class={['sub', { 'tx-warn': state === 'open' }]}>{t(`sso.state.${state}`)}</span>
          </span>
        </dt>
        <dd>
          {#if shown !== step}
            {#if state === 'done'}
              <div class="row">
                <span>{summary(step, settings)}</span>
                <button type="button" class="linkish" disabled={busy || editing !== null} onclick={() => { editing = step; reset(); }}>{t('sso.change')}</button>
              </div>
            {:else}
              <span class="hint">{t('sso.later', { step: index })}</span>
            {/if}
          {:else if step === 'register'}
            <div class="stack">
              <span>{t('sso.register.intro')}</span>
              <div class="f">
                <span>{t('sso.register.redirect')}</span>
                <div class="stack">
                  <span class="row"><code class="mono">{settings.redirectUri}</code><button type="button" onclick={() => void copy(settings.redirectUri, 'redirect')}>{copied === 'redirect' ? t('sso.copied') : t('sso.copy')}</button></span>
                  <span class="hint">{t('sso.register.redirectHint')}</span>
                </div>
                <span>{t('sso.register.signOut')}</span>
                <div class="stack">
                  <span class="row"><code class="mono">{settings.signOutRedirectUri}</code><button type="button" onclick={() => void copy(settings.signOutRedirectUri, 'signout')}>{copied === 'signout' ? t('sso.copied') : t('sso.copy')}</button></span>
                  <span class="hint">{t('sso.register.signOutHint')}</span>
                </div>
              </div>
              <div class="tb">
                <button type="button" class="pri" onclick={() => { registered = true; editing = null; }}>{t('sso.continue')}</button>
              </div>
            </div>
          {:else if step === 'connect'}
            <div class="stack">
              <div class="f">
                <label for="sso-issuer">{t('sso.connect.issuer')}</label>
                <div class="stack">
                  <input id="sso-issuer" type="text" spellcheck="false" autocomplete="off" value={form.issuer} disabled={busy} aria-invalid={issueFor(issues, 'sso.issuer') !== null || issueFor(issues, 'issuer') !== null} oninput={(event) => change({ issuer: event.currentTarget.value })} />
                  {#if issueFor(issues, 'sso.issuer') ?? issueFor(issues, 'issuer')}<span class="error-line">{issueFor(issues, 'sso.issuer') ?? issueFor(issues, 'issuer')}</span>{:else}<span class="hint">{t('sso.connect.issuerHint')}</span>{/if}
                </div>
                <label for="sso-client">{t('sso.connect.client')}</label>
                <div class="stack">
                  <input id="sso-client" type="text" class="narrow" spellcheck="false" autocomplete="off" value={form.clientId} disabled={busy} oninput={(event) => change({ clientId: event.currentTarget.value })} />
                  {#if issueFor(issues, 'sso.clientId')}<span class="error-line">{issueFor(issues, 'sso.clientId')}</span>{:else}<span class="hint">{t('sso.connect.clientHint')}</span>{/if}
                </div>
                <SecretChoice
                  id="sso-secret"
                  label={t('sso.connect.secret')}
                  {choice}
                  {issues}
                  prefix="secretReferences.client-secret"
                  disabled={busy}
                  onchange={(next) => { choice = next; reset(); }}>
                  {#snippet stored()}
                    <input id="sso-secret" type="password" class="narrow" autocomplete="new-password" spellcheck="false" value={form!.clientSecret} placeholder={secretIsSet(settings) ? t('sso.connect.secretStored') : ''} disabled={busy} oninput={(event) => change({ clientSecret: event.currentTarget.value })} />
                    <span class="hint">{secretIsSet(settings) ? t('sso.connect.secretKeep') : t('sso.connect.secretHint')}</span>
                  {/snippet}
                </SecretChoice>
                <label for="sso-scopes">{t('sso.connect.scopes')}</label>
                <div class="stack">
                  <input id="sso-scopes" type="text" class="narrow" spellcheck="false" autocomplete="off" value={form.scopes} disabled={busy} oninput={(event) => change({ scopes: event.currentTarget.value })} />
                  {#if issueFor(issues, 'sso.scopes')}<span class="error-line">{issueFor(issues, 'sso.scopes')}</span>{:else}<span class="hint">{t('sso.connect.scopesHint')}</span>{/if}
                </div>
              </div>
              <div class="row reading">
                <button type="button" disabled={busy || testing || form.issuer.trim() === ''} onclick={() => void runTest()}>{testing ? t('sso.connect.testing') : t('sso.connect.test')}</button>
              </div>
              <ActionResult outcome={testOutcome} tasks={false} />
              <div class="tb">
                <button type="button" class="pri" disabled={busy || !tested || form.clientId.trim() === ''} aria-describedby="sso-connect-why" onclick={() => void save('connect')}>{busy ? t('busy.saving') : t('sso.saveContinue')}</button>
                {#if editing === 'connect'}<button type="button" disabled={busy} onclick={() => { editing = null; form = formOf(settings); reset(); }}>{t('sso.cancel')}</button>{/if}
                <span class="hint inline" id="sso-connect-why">{tested ? '' : t('sso.connect.testFirst')}</span>
              </div>
            </div>
          {:else if step === 'people'}
            <div class="stack">
              <div class="f">
                <span>{t('sso.people.source')}</span>
                <div class="stack">
                  <Segmented name="sso-source" label={t('sso.people.source')} options={roleSources.map((value) => ({ value, label: t(`sso.people.source.${value}`) }))} value={form.roleSource} disabled={busy} onchange={(value) => change({ roleSource: value })} />
                  <span class="hint">{t(`sso.people.source.${form.roleSource}Hint`)}</span>
                </div>
                <span>{t('sso.people.mappings')}</span>
                <div class="stack">
                  {#if form.mappings.length > 0}
                    <table class="mappings">
                      <thead><tr><th scope="col">{t('sso.people.group')}</th><th scope="col">{t('sso.people.role')}</th><th scope="col"><span class="sr-only">{t('sso.people.remove')}</span></th></tr></thead>
                      <tbody>
                        {#each form.mappings as mapping, position (position)}
                          {const problem = $derived(mappingProblems.find((item) => item.index === position))}
                          <tr>
                            <td>
                              <input type="text" class="narrow" spellcheck="false" autocomplete="off" aria-label={t('sso.people.groupOf', { row: position + 1 })} value={mapping.group} disabled={busy} aria-invalid={problem !== undefined} oninput={(event) => setMapping(position, { group: event.currentTarget.value })} />
                              {#if problem !== undefined}<span class="error-line">{t(`sso.people.${problem.key}`)}</span>{/if}
                            </td>
                            <td>
                              <select class="fit" aria-label={t('sso.people.roleOf', { row: position + 1 })} value={mapping.role} disabled={busy} onchange={(event) => setMapping(position, { role: event.currentTarget.value as Role })}>
                                {#each roleOptions as option (option.value)}<option value={option.value}>{option.label}</option>{/each}
                              </select>
                            </td>
                            <td><button type="button" class="linkish" disabled={busy} onclick={() => removeMapping(position)}>{t('sso.people.remove')}</button></td>
                          </tr>
                        {/each}
                      </tbody>
                    </table>
                  {/if}
                  <div class="tb"><button type="button" disabled={busy} onclick={addMapping}>{t('sso.people.add')}</button></div>
                  {#if issueFor(issues, 'sso.roleMappings')}<span class="error-line">{issueFor(issues, 'sso.roleMappings')}</span>{:else if peopleProblem === 'mappingRequired'}<span class="hint tx-warn">{t('sso.people.mappingRequired')}</span>{:else}<span class="hint">{t('sso.people.mappingsHint')}</span>{/if}
                </div>
                {#if form.roleSource === 'laganor'}
                  <label for="sso-default">{t('sso.people.defaultRole')}</label>
                  <div class="stack">
                    <select id="sso-default" class="fit" value={form.defaultRole ?? ''} disabled={busy} onchange={(event) => change({ defaultRole: event.currentTarget.value === '' ? null : (event.currentTarget.value as Role) })}>
                      <option value="">{t('sso.people.noDefault')}</option>
                      {#each roleOptions as option (option.value)}<option value={option.value}>{option.label}</option>{/each}
                    </select>
                    {#if peopleProblem === 'defaultRoleRequired'}<span class="hint tx-warn">{t('sso.people.defaultRoleRequired')}</span>{:else}<span class="hint">{t('sso.people.defaultRoleHint')}</span>{/if}
                  </div>
                {/if}
              </div>
              <div class="swl">
                <label>
                  <span class="stack">
                    <span>{t('sso.people.create')}</span>
                    <span class="hint">{form.createUsers ? t('sso.people.createOn') : t('sso.people.createOff')}</span>
                  </span>
                  <input type="checkbox" role="switch" class="sw" checked={form.createUsers} disabled={busy} onchange={(event) => change({ createUsers: event.currentTarget.checked })} />
                </label>
              </div>
              <div class="tb"><button type="button" class="linkish" aria-expanded={showClaims} onclick={() => (showClaims = !showClaims)}>{showClaims ? t('sso.people.hideClaims') : t('sso.people.showClaims')}</button></div>
              {#if showClaims}
                <div class="f">
                  <label for="sso-user-claim">{t('sso.people.userClaim')}</label>
                  <div class="stack">
                    <input id="sso-user-claim" type="text" class="narrow mono" spellcheck="false" value={form.userNameClaim} disabled={busy} oninput={(event) => change({ userNameClaim: event.currentTarget.value })} />
                    <span class="hint">{t('sso.people.userClaimHint')}</span>
                  </div>
                  <label for="sso-name-claim">{t('sso.people.nameClaim')}</label>
                  <div class="stack">
                    <input id="sso-name-claim" type="text" class="narrow mono" spellcheck="false" value={form.displayNameClaim} disabled={busy} oninput={(event) => change({ displayNameClaim: event.currentTarget.value })} />
                  </div>
                  <label for="sso-groups-claim">{t('sso.people.groupsClaim')}</label>
                  <div class="stack">
                    <input id="sso-groups-claim" type="text" class="narrow mono" spellcheck="false" value={form.groupsClaim} disabled={busy} oninput={(event) => change({ groupsClaim: event.currentTarget.value })} />
                    <span class="hint">{t('sso.people.groupsClaimHint')}</span>
                  </div>
                </div>
              {/if}
              <div class="tb">
                <button type="button" class="pri" disabled={busy || mappingProblems.length > 0 || peopleProblem !== null} onclick={() => void save('people')}>{busy ? t('busy.saving') : t('sso.saveContinue')}</button>
                {#if editing === 'people'}<button type="button" disabled={busy} onclick={() => { editing = null; form = formOf(settings); reset(); }}>{t('sso.cancel')}</button>{/if}
              </div>
            </div>
          {:else}
            <div class="stack">
              <div class="f">
                <label for="sso-name">{t('sso.switch.name')}</label>
                <div class="stack">
                  <input id="sso-name" type="text" class="narrow" value={form.displayName} disabled={busy} aria-invalid={issueFor(issues, 'sso.displayName') !== null} oninput={(event) => change({ displayName: event.currentTarget.value })} />
                  {#if issueFor(issues, 'sso.displayName')}<span class="error-line">{issueFor(issues, 'sso.displayName')}</span>{:else}<span class="hint">{t('sso.switch.nameHint', { name: form.displayName.trim() === '' ? t('sso.switch.nameExample') : form.displayName.trim() })}</span>{/if}
                </div>
                <span>{t('sso.switch.password')}</span>
                <div class="stack">
                  <Segmented name="sso-password" label={t('sso.switch.password')} options={passwordModes.map((value) => ({ value, label: t(`sso.password.${value}`) }))} value={form.passwordSignIn} disabled={busy} onchange={(value) => change({ passwordSignIn: value })} />
                  <span class={['hint', { 'tx-warn': form.passwordSignIn === 'nobody' }]}>{t(`sso.switch.password.${form.passwordSignIn}Hint`)}</span>
                </div>
              </div>
              <div class="swl">
                <label>
                  <span class="stack">
                    <span>{t('users.rules.sso')}</span>
                    <span class="hint">{form.enabled ? t('sso.switch.onHint') : t('sso.switch.offHint')}</span>
                  </span>
                  <input type="checkbox" role="switch" class="sw" checked={form.enabled} disabled={busy} onchange={(event) => change({ enabled: event.currentTarget.checked })} />
                </label>
              </div>
              <div class="tb">
                <button type="button" class="pri" disabled={busy || form.displayName.trim() === ''} onclick={() => void save('switch')}>{busy ? t('busy.saving') : t('sso.save')}</button>
                {#if editing === 'switch'}<button type="button" disabled={busy} onclick={() => { editing = null; form = formOf(settings); reset(); }}>{t('sso.cancel')}</button>{/if}
                <span class="hint inline">{t('sso.switch.tryIt')}</span>
              </div>
            </div>
          {/if}
          {#if stepResult?.step === step}<ActionResult outcome={stepOutcome} tasks={false} />{/if}
        </dd>
      {/each}
    </dl>
  {/if}
</section>
