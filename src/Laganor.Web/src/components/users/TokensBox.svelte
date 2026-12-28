<script lang="ts">
  import { onDestroy, tick } from 'svelte';
  import { api, session } from '../../lib/app.svelte';
  import type { ApiToken, CreatedApiToken, Role } from '../../lib/api/types';
  import { describeError, errorOutcome } from '../../lib/errors';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcDay, formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import { expiresUtc, expiryChoices, roleIncludes, roles, tokenExpiry, tokenLifeText } from '../../lib/users';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import Segmented from '../Segmented.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: UsersPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const tokens = $derived(page.activeTokens);
  const maxDays = $derived(page.security.data?.value.apiTokenMaxLifetimeDays ?? null);
  const owners = $derived((page.users.data ?? []).filter((user) => user.enabled));

  let revoking = $state<ApiToken | null>(null);
  let busy = $state(false);
  let failure = $state<string | null>(null);
  let revokeOf = $state<OutcomeOf | null>(null);
  const revokeOutcome = $derived(revokeOf === null ? null : revokeOf());
  let issues = $state<FieldIssue[]>([]);
  let name = $state('');
  let ownerId = $state<string>(session.me?.user.id ?? '');
  let role = $state<Role>('viewer');
  let expiry = $state('90');
  let created = $state<{ token: string; name: string; owner: string } | null>(null);
  let copied = $state(false);

  const owner = $derived(owners.find((user) => user.id === ownerId) ?? null);
  const choices = $derived(expiryChoices(maxDays));
  const roleOptions = $derived(
    roles.map((candidate) => ({ value: candidate, label: t(`role.${candidate}`), disabled: owner === null || !roleIncludes(owner.role, candidate) }))
  );

  $effect(() => {
    if (!choices.includes(expiry)) {
      expiry = choices[Math.min(1, choices.length - 1)] ?? '30';
    }
  });

  $effect(() => {
    if (owner !== null && !roleIncludes(owner.role, role)) {
      role = owner.role;
    }
  });

  onDestroy(() => {
    created = null;
  });

  function expiryLabel(choice: string): string {
    return choice === 'never' ? t('users.tokens.noExpiry') : tokenLifeText(Number(choice), kit);
  }

  async function create(): Promise<void> {
    issues = [];
    failure = null;
    revokeOf = null;
    if (name.trim() === '') {
      issues = [{ field: 'name', text: t('users.tokens.nameRequired') }];
      document.getElementById('t-name')?.focus();
      return;
    }
    busy = true;
    try {
      const result = (await api.post<CreatedApiToken>('/tokens', { name: name.trim(), ownerId, role, expiresUtc: expiresUtc(expiry, new Date()) })).data;
      created = { token: result.token, name: result.details.name, owner: result.details.ownerName ?? owner?.userName ?? '' };
      copied = false;
      page.creatingToken = false;
      name = '';
      await onchanged();
      await tick();
      document.getElementById('t-secret')?.focus();
    } catch (error) {
      issues = issuesFromError(error);
      failure = issues.length > 0 ? null : describeError(error, t).title;
    } finally {
      busy = false;
    }
  }

  async function copy(): Promise<void> {
    if (created === null) {
      return;
    }
    try {
      await navigator.clipboard.writeText(created.token);
      copied = true;
    } catch {
      copied = false;
      failure = t('users.tokens.copyFailed');
    }
  }

  async function revoke(): Promise<void> {
    const token = revoking;
    if (token === null) {
      return;
    }
    busy = true;
    failure = null;
    revokeOf = null;
    const tokenName = token.name;
    try {
      await api.delete(`/tokens/${encodeURIComponent(token.id)}`);
      revokeOf = doneOf(() => t('users.tokens.revokedTitle'), () => t('users.tokens.revoked', { name: tokenName }));
      revoking = null;
      await onchanged();
    } catch (error) {
      revokeOf = errorOutcome(() => t('users.tokens.notRevokedTitle'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<section class="box wide" aria-label={t('users.tokens.title')}>
  <h2>{t('users.tokens.title')}<span>{t('users.tokens.aside')}</span></h2>
  {#if page.tokens.data === null}
    <StateMessage status={page.tokens.status} error={page.tokens.error} />
  {:else}
    {#if tokens.length === 0}
      <p class="msg">{t('users.tokens.none')}</p>
    {:else}
      <table class="tokens">
        <thead>
          <tr>
            <th scope="col">{t('users.tokens.col.name')}</th>
            <th scope="col">{t('users.tokens.col.prefix')}</th>
            <th scope="col">{t('users.tokens.col.owner')}</th>
            <th scope="col">{t('users.tokens.col.role')}</th>
            <th scope="col">{t('users.tokens.col.created')}</th>
            <th scope="col">{t('users.tokens.col.expires')}</th>
            <th scope="col">{t('users.tokens.col.used')}</th>
            <th scope="col">{t('users.tokens.col.from')}</th>
            <th scope="col"><span class="sr-only">{t('users.tokens.col.actions')}</span></th>
          </tr>
        </thead>
        <tbody>
          {#each tokens as token (token.id)}
            {const expires = $derived(tokenExpiry(token, page.now, kit))}
            <tr>
              <th scope="row" class="wrap">{token.name}</th>
              <td class="mono">{token.prefix}</td>
              <td class="mono">{token.ownerName ?? ''}</td>
              <td>{t(`role.${token.role}`)}</td>
              <td class="mono">{formatUtcDay(token.createdUtc)}</td>
              <td class={['wrap', { 'tx-warn': expires.tone === 'warn' }]}>{expires.text}</td>
              <td class="mono">{token.lastUsedUtc == null ? t('users.never') : formatUtcMinute(token.lastUsedUtc)}</td>
              <td class="mono">{token.lastUsedAddress ?? t('users.notApplicable')}</td>
              <td><button type="button" class="linkish acc" disabled={busy} onclick={() => { revoking = token; revokeOf = null; }}>{t('users.tokens.revoke')}</button></td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}

    {#if revoking !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="t-revoke-title">
        <div class="stack">
          <strong id="t-revoke-title">{t('users.tokens.revokeQuestion', { name: revoking.name, prefix: revoking.prefix })}</strong>
          <span>{t('users.tokens.revokeConsequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={() => void revoke()}>{busy ? t('users.tokens.revoking') : t('users.tokens.revokeConfirm')}</button>
          <button type="button" disabled={busy} onclick={() => (revoking = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    <ActionResult outcome={revokeOutcome} tasks={false} />

    {#if created !== null}
      <div class="sep token-once" role="group" aria-labelledby="t-once-title">
        <p class="msg"><strong class="value" id="t-once-title">{t('users.tokens.onceTitle', { name: created.name, owner: created.owner })}</strong><span class="sub block tx-warn">{t('users.tokens.onceText')}</span></p>
        <div class="f">
          <label for="t-secret">{t('users.tokens.value')}</label>
          <div class="stack">
            <input id="t-secret" type="text" class="mono" readonly value={created.token} onfocus={(event) => event.currentTarget.select()} />
            <span class="hint" role="status">{copied ? t('users.tokens.copied') : t('users.tokens.useWith')}</span>
          </div>
          <span></span>
          <div class="tb">
            <button type="button" class="pri" onclick={() => void copy()}>{t('users.tokens.copy')}</button>
            <button type="button" onclick={() => (created = null)}>{t('users.tokens.doneButton')}</button>
          </div>
        </div>
      </div>
    {/if}

    {#if page.creatingToken}
      <div class="sep" role="group" aria-labelledby="t-new-title">
        <p class="msg"><strong class="value" id="t-new-title">{t('users.tokens.createTitle')}</strong><span class="sub block">{t('users.tokens.createIntro')}</span></p>
        <div class="f">
          <label for="t-name">{t('users.tokens.name')}</label>
          <div class="stack">
            <input id="t-name" type="text" class="narrow" maxlength="100" autocomplete="off" bind:value={name} disabled={busy} aria-invalid={issueFor(issues, 'name') !== null} />
            {#if issueFor(issues, 'name') !== null}<span class="error-line">{issueFor(issues, 'name')}</span>{:else}<span class="hint">{t('users.tokens.nameHint')}</span>{/if}
          </div>
          <label for="t-owner">{t('users.tokens.owner')}</label>
          <div class="stack">
            <select id="t-owner" class="fit" bind:value={ownerId} disabled={busy}>
              {#each owners as user (user.id)}<option value={user.id}>{user.userName} ({t(`role.${user.role}`)})</option>{/each}
            </select>
            {#if issueFor(issues, 'ownerId') !== null}<span class="error-line">{issueFor(issues, 'ownerId')}</span>{:else}<span class="hint">{t('users.tokens.ownerHint')}</span>{/if}
          </div>
          <span>{t('users.tokens.role')}</span>
          <div class="stack">
            <Segmented name="t-role" label={t('users.tokens.role')} options={roleOptions} value={role} onchange={(value) => (role = value)} />
            {#if issueFor(issues, 'role') !== null}<span class="error-line">{issueFor(issues, 'role')}</span>{:else}<span class="hint">{t('users.tokens.roleHint', { owner: owner?.userName ?? '', role: owner === null ? '' : t(`role.${owner.role}`) })}</span>{/if}
          </div>
          <label for="t-expiry">{t('users.tokens.expires')}</label>
          <div class="stack">
            <select id="t-expiry" class="fit" bind:value={expiry} disabled={busy}>
              {#each choices as choice (choice)}<option value={choice}>{expiryLabel(choice)}</option>{/each}
            </select>
            {#if issueFor(issues, 'expiresUtc') !== null}<span class="error-line">{issueFor(issues, 'expiresUtc')}</span>{:else}<span class="hint">{maxDays === null ? t('users.tokens.expiryHint') : t('users.tokens.expiryRule', { limit: tokenLifeText(maxDays, kit) })}</span>{/if}
          </div>
          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy} onclick={() => void create()}>{t('users.tokens.create')}</button>
            <button type="button" disabled={busy} onclick={() => { page.creatingToken = false; issues = []; }}>{t('users.cancel')}</button>
          </div>
        </div>
      </div>
    {/if}
    {#if failure !== null}<p class="msg err sep" role="alert">{failure}</p>{/if}
  {/if}
</section>
