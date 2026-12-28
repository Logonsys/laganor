<script lang="ts">
  import { tick } from 'svelte';
  import { api, session } from '../../lib/app.svelte';
  import type { Role, User } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, runningOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor, issuesFromError, passwordLength, type FieldIssue } from '../../lib/setup';
  import { isLastAdministrator, isLocked, roles, signInMethod, userState } from '../../lib/users';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import Segmented from '../Segmented.svelte';
  import StateMessage from '../StateMessage.svelte';
  import PasswordPair from './PasswordPair.svelte';

  interface Props {
    page: UsersPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  type Action = 'role' | 'reset' | 'end' | 'delete' | 'disable' | null;
  type Work = 'role' | 'reset' | 'unlock' | 'end' | 'delete' | 'disable' | 'enable' | 'add';

  const titles: Record<Work, [string, string]> = {
    role: ['result.saved', 'result.notSaved'],
    reset: ['users.result.reset', 'users.result.notReset'],
    unlock: ['users.result.unlocked', 'users.result.notUnlocked'],
    end: ['users.result.ended', 'users.result.notEnded'],
    delete: ['result.deleted', 'result.notDeleted'],
    disable: ['users.result.disabled', 'result.notChanged'],
    enable: ['users.result.enabled', 'result.notChanged'],
    add: ['result.added', 'result.notAdded']
  };

  const kit = { t, plural: i18n.plural };
  const users = $derived(page.users.data);
  const selected = $derived(page.selectedUser);
  const minimum = $derived(page.security.data?.value.minimumPasswordLength ?? 12);
  const lastAdmin = $derived(selected !== null && users !== null && isLastAdministrator(selected, users));
  const roleOptions = $derived(roles.map((role) => ({ value: role, label: t(`role.${role}`) })));

  let action = $state<Action>(null);
  let disabling = $state<User | null>(null);
  let busy = $state(false);
  let working = $state<Work | null>(null);
  let result = $state<{ at: string; outcomeOf: OutcomeOf } | null>(null);
  const outcome = $derived(result === null ? null : result.outcomeOf());
  let issues = $state<FieldIssue[]>([]);
  let newRole = $state<Role>('viewer');
  let resetPassword = $state('');
  let resetAgain = $state('');
  let resetChange = $state(true);
  let resetLeaked = $state(false);
  let addName = $state('');
  let addDisplay = $state('');
  let addRole = $state<Role>('operator');
  let addConsole = $state(true);
  let addPassword = $state('');
  let addAgain = $state('');
  let addChange = $state(true);
  let addLeaked = $state(false);

  function select(user: User): void {
    page.selectedUserId = user.id;
    action = null;
    result = null;
    issues = [];
    newRole = user.role;
    clearSecrets();
  }

  function clearSecrets(): void {
    resetPassword = '';
    resetAgain = '';
    addPassword = '';
    addAgain = '';
  }

  async function run(kind: Work, at: string, work: () => Promise<() => string>): Promise<void> {
    const [doneTitle, failedTitle] = titles[kind];
    busy = true;
    working = kind;
    result = kind === 'enable' ? { at, outcomeOf: runningOf(() => t('users.busy.enable')) } : null;
    try {
      const text = await work();
      result = { at, outcomeOf: doneOf(() => t(doneTitle), text) };
      action = null;
      disabling = null;
      clearSecrets();
      await onchanged();
    } catch (error) {
      issues = issuesFromError(error, { newPassword: 'reset', password: 'add' });
      result = { at, outcomeOf: issues.length > 0 ? failedOf(() => t(failedTitle), () => t('result.fixFields')) : errorOutcome(() => t(failedTitle), error, t) };
    } finally {
      busy = false;
      working = null;
    }
  }

  function etag(user: User): number {
    return user.version;
  }

  function setEnabled(user: User, enabled: boolean): void {
    if (!enabled) {
      page.selectedUserId = user.id;
      disabling = user;
      action = 'disable';
      return;
    }
    const name = user.userName;
    void run('enable', user.id, async () => {
      await api.post(`/users/${encodeURIComponent(user.id)}/enable`, undefined, { ifMatch: etag(user) });
      return () => t('users.done.enabled', { user: name });
    });
  }

  function confirmDisable(): void {
    const user = disabling;
    if (user === null) {
      return;
    }
    const name = user.userName;
    void run('disable', 'panel', async () => {
      await api.post(`/users/${encodeURIComponent(user.id)}/disable`, undefined, { ifMatch: etag(user) });
      return () => t('users.done.disabled', { user: name });
    });
  }

  function changeRole(): void {
    const user = selected;
    if (user === null) {
      return;
    }
    const name = user.userName;
    const role = newRole;
    void run('role', 'panel', async () => {
      await api.put(`/users/${encodeURIComponent(user.id)}/role`, { role }, { ifMatch: etag(user) });
      return () => t('users.done.role', { user: name, role: t(`role.${role}`) });
    });
  }

  function reset(): void {
    const user = selected;
    if (user === null) {
      return;
    }
    issues = [];
    if (passwordLength(resetPassword) < minimum) {
      issues = [{ field: 'reset', text: t('wizard.admin.passwordTooShort', { count: minimum }) }];
    } else if (resetLeaked) {
      issues = [{ field: 'reset', text: t('wizard.admin.leaked') }];
    }
    if (resetPassword !== resetAgain) {
      issues = [...issues, { field: 'again', text: t('wizard.admin.mismatch') }];
    }
    if (issues.length > 0) {
      return;
    }
    const name = user.userName;
    const change = resetChange;
    void run('reset', 'panel', async () => {
      await api.post(`/users/${encodeURIComponent(user.id)}/reset-password`, { newPassword: resetPassword, changeRequired: change }, { ifMatch: etag(user) });
      return () => t(change ? 'users.done.resetChange' : 'users.done.reset', { user: name });
    });
  }

  function unlock(): void {
    const user = selected;
    if (user === null) {
      return;
    }
    const name = user.userName;
    action = null;
    void run('unlock', 'panel', async () => {
      await api.post(`/users/${encodeURIComponent(user.id)}/unlock`, undefined, { ifMatch: etag(user) });
      return () => t('users.done.unlocked', { user: name });
    });
  }

  function endSessions(): void {
    const user = selected;
    if (user === null) {
      return;
    }
    const name = user.userName;
    void run('end', 'panel', async () => {
      const ended = (await api.delete<{ ended: number }>(`/users/${encodeURIComponent(user.id)}/sessions`)).data.ended;
      return () => i18n.plural('users.done.sessionsEnded', ended, { user: name });
    });
  }

  function remove(): void {
    const user = selected;
    if (user === null) {
      return;
    }
    const name = user.userName;
    void run('delete', 'panel', async () => {
      await api.delete(`/users/${encodeURIComponent(user.id)}`, { ifMatch: etag(user) });
      page.selectedUserId = null;
      return () => t('users.done.deleted', { user: name });
    });
  }

  function add(): void {
    issues = [];
    if (addName.trim() === '') {
      issues = [{ field: 'userName', text: t('wizard.admin.userNameRequired') }];
    }
    if (addConsole) {
      if (passwordLength(addPassword) < minimum) {
        issues = [...issues, { field: 'add', text: t('wizard.admin.passwordTooShort', { count: minimum }) }];
      } else if (addLeaked) {
        issues = [...issues, { field: 'add', text: t('wizard.admin.leaked') }];
      }
      if (addPassword !== addAgain) {
        issues = [...issues, { field: 'again', text: t('wizard.admin.mismatch') }];
      }
    }
    if (issues.length > 0) {
      return;
    }
    const viaConsole = addConsole;
    void run('add', 'add', async () => {
      const body = addConsole
        ? { userName: addName.trim(), displayName: addDisplay.trim() === '' ? null : addDisplay.trim(), role: addRole, password: addPassword, passwordChangeRequired: addChange }
        : { userName: addName.trim(), displayName: addDisplay.trim() === '' ? null : addDisplay.trim(), role: addRole, consoleSignIn: false };
      const created = (await api.post<User>('/users', body)).data;
      page.addingUser = false;
      page.selectedUserId = created.id;
      const name = created.userName;
      addName = '';
      addDisplay = '';
      const role = created.role;
      return () => t(viaConsole ? 'users.done.added' : 'users.done.addedApi', { user: name, role: t(`role.${role}`) });
    });
  }

  async function open(next: Action): Promise<void> {
    action = action === next ? null : next;
    issues = [];
    result = null;
    await tick();
    if (action === 'reset') {
      document.getElementById('u-reset-pw')?.focus();
    }
  }

  const actionsDisabled = $derived(selected === null || busy);
  const ownAccount = $derived(selected !== null && selected.id === session.me?.user.id);
</script>

<section class="box wide" aria-label={t('users.table.title')}>
  <h2>{t('users.table.title')}</h2>
  {#if users === null}
    <StateMessage status={page.users.status} error={page.users.error} />
  {:else}
    <table class="users">
      <thead>
        <tr>
          <th scope="col">{t('users.col.userName')}</th>
          <th scope="col">{t('users.col.name')}</th>
          <th scope="col">{t('users.col.role')}</th>
          <th scope="col">{t('users.col.method')}</th>
          <th scope="col">{t('users.col.lastSignIn')}</th>
          <th scope="col">{t('users.col.from')}</th>
          <th scope="col">{t('users.col.state')}</th>
          <th scope="col" class="num">{t('users.col.enabled')}</th>
        </tr>
      </thead>
      <tbody>
        {#each users as user (user.id)}
          {const state = $derived(userState(user, page.now, kit))}
          {const method = $derived(signInMethod(user, page.requireSecondFactor, kit, page.sso.data?.displayName))}
          <tr class={{ sel: selected?.id === user.id }}>
            <th scope="row"><button type="button" class="linkish mono" aria-pressed={selected?.id === user.id} onclick={() => select(user)}>{user.userName}</button></th>
            <td class="wrap">{user.displayName}</td>
            <td>{t(`role.${user.role}`)}</td>
            <td class={['wrap', { 'tx-warn': method.tone === 'warn' }]}>{method.text}</td>
            <td class="mono">{user.consoleSignIn === false ? t('users.notApplicable') : user.lastSignInUtc == null ? t('users.never') : formatUtcMinute(user.lastSignInUtc)}</td>
            <td class="mono">{user.lastSignInAddress ?? t('users.notApplicable')}</td>
            <td class={['wrap', { 'tx-warn': state.tone === 'warn' }]}>{state.text}</td>
            <td class="num"><input type="checkbox" role="switch" class="sw" aria-label={t('users.enableAria', { user: user.userName })} checked={user.enabled} disabled={busy || (user.enabled && isLastAdministrator(user, users))} onchange={(event) => { const on = event.currentTarget.checked; event.currentTarget.checked = user.enabled; setEnabled(user, on); }} /></td>
          </tr>
          {#if result?.at === user.id}<tr class="row-result"><td colspan="8"><ActionResult {outcome} tasks={false} /></td></tr>{/if}
        {/each}
      </tbody>
    </table>
    <div class="status-panel">
      <div class="row">
        <div class="tb">
          <button type="button" disabled={actionsDisabled || lastAdmin} aria-expanded={action === 'role'} onclick={() => void open('role')}>{t('users.action.role')}</button>
          <button type="button" disabled={actionsDisabled || selected?.consoleSignIn === false || selected?.signIn === 'sso'} aria-expanded={action === 'reset'} onclick={() => void open('reset')}>{t('users.action.reset')}</button>
          <button type="button" disabled={actionsDisabled || selected === null || !isLocked(selected, page.now)} onclick={unlock}>{working === 'unlock' ? t('users.busy.unlock') : t('users.action.unlock')}</button>
          <button type="button" disabled={actionsDisabled || (selected?.activeSessions ?? 0) === 0} aria-expanded={action === 'end'} onclick={() => void open('end')}>{t('users.action.end')}</button>
          <button type="button" disabled={actionsDisabled || lastAdmin || ownAccount} aria-expanded={action === 'delete'} onclick={() => void open('delete')}>{t('users.action.delete')}</button>
        </div>
        <span class="hint inline">{selected === null ? t('users.action.select') : lastAdmin ? t('users.action.lastAdmin', { user: selected.userName }) : t('users.action.lastAdminRule')}</span>
      </div>
    </div>

    {#if action === 'disable' && disabling !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="u-disable-title">
        <div class="stack">
          <strong id="u-disable-title">{t('users.disable.question', { user: disabling.userName })}</strong>
          <span>{t('users.disable.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={confirmDisable}>{working === 'disable' ? t('users.busy.disable') : t('users.disable.confirm')}</button>
          <button type="button" disabled={busy} onclick={() => { action = null; disabling = null; }}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}

    {#if selected !== null && action === 'role'}
      <div class="f sep" role="group" aria-label={t('users.role.title', { user: selected.userName })}>
        <span>{t('users.role.label', { user: selected.userName })}</span>
        <div class="stack">
          <Segmented name="u-role" label={t('users.role.label', { user: selected.userName })} options={roleOptions} value={newRole} onchange={(value) => (newRole = value)} />
          <span class="hint">{t(`users.role.hint.${newRole}`)}</span>
        </div>
        <span></span>
        <div class="tb">
          <button type="button" class="pri" disabled={busy || newRole === selected.role} onclick={changeRole}>{working === 'role' ? t('busy.saving') : t('users.role.save')}</button>
          <button type="button" disabled={busy} onclick={() => (action = null)}>{t('users.cancel')}</button>
        </div>
      </div>
    {/if}

    {#if selected !== null && action === 'reset'}
      <div class="sep" role="group" aria-labelledby="u-reset-title">
        <p class="msg"><strong class="value" id="u-reset-title">{t('users.reset.title', { user: selected.userName })}</strong><span class="sub block">{t('users.reset.intro')}</span></p>
        <div class="f">
          <PasswordPair prefix="u-reset" label={t('users.reset.password')} userName={selected.userName} {minimum} bind:password={resetPassword} bind:again={resetAgain} bind:leaked={resetLeaked} {issues} passwordField="reset" disabled={busy} />
          <span>{t('users.reset.change')}</span>
          <div class="stack">
            <label class="opt"><input type="checkbox" role="switch" class="sw" bind:checked={resetChange} disabled={busy} aria-describedby="u-reset-change-hint" /><span class="sr-only">{t('users.reset.change')}</span></label>
            <span class="hint" id="u-reset-change-hint">{resetChange ? t('users.reset.changeOn') : t('users.reset.changeOff')}</span>
          </div>
          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy || resetPassword === ''} onclick={reset}>{working === 'reset' ? t('users.busy.reset') : t('users.reset.save')}</button>
            <button type="button" disabled={busy} onclick={() => { action = null; clearSecrets(); }}>{t('users.cancel')}</button>
          </div>
        </div>
      </div>
    {/if}

    {#if selected !== null && action === 'end'}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="u-end-title">
        <div class="stack">
          <strong id="u-end-title">{i18n.plural('users.end.question', selected.activeSessions ?? 0, { user: selected.userName })}</strong>
          <span>{ownAccount ? t('users.end.own') : t('users.end.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={endSessions}>{working === 'end' ? t('users.busy.end') : t('users.end.confirm')}</button>
          <button type="button" disabled={busy} onclick={() => (action = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}

    {#if selected !== null && action === 'delete'}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="u-delete-title">
        <div class="stack">
          <strong id="u-delete-title">{t('users.delete.question', { user: selected.userName })}</strong>
          <span>{t('users.delete.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={remove}>{working === 'delete' ? t('busy.deleting') : t('users.delete.confirm')}</button>
          <button type="button" disabled={busy} onclick={() => (action = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    {#if result?.at === 'panel'}<ActionResult {outcome} tasks={false} />{/if}

    {#if page.addingUser}
      <div class="sep" role="group" aria-labelledby="u-new-title">
        <p class="msg"><strong class="value" id="u-new-title">{t('users.add.title')}</strong><span class="sub block">{t('users.add.intro')}</span></p>
        <div class="f">
          <label for="u-new-name">{t('users.add.userName')}</label>
          <div class="stack">
            <input id="u-new-name" type="text" class="narrow mono" autocomplete="off" autocapitalize="none" spellcheck="false" maxlength="64" bind:value={addName} disabled={busy} aria-invalid={issueFor(issues, 'userName') !== null} />
            {#if issueFor(issues, 'userName') !== null}<span class="error-line">{issueFor(issues, 'userName')}</span>{:else}<span class="hint">{t('users.add.userNameHint')}</span>{/if}
          </div>
          <label for="u-new-display">{t('users.add.name')}</label>
          <div class="stack">
            <input id="u-new-display" type="text" class="narrow" autocomplete="off" maxlength="128" bind:value={addDisplay} disabled={busy} />
            <span class="hint">{t('users.add.nameHint')}</span>
          </div>
          <span>{t('users.add.role')}</span>
          <div class="stack">
            <Segmented name="u-new-role" label={t('users.add.role')} options={roleOptions} value={addRole} onchange={(value) => (addRole = value)} />
            <span class="hint">{t(`users.role.hint.${addRole}`)}</span>
          </div>
          <span>{t('users.add.console')}</span>
          <div class="stack">
            <label class="opt"><input type="checkbox" role="switch" class="sw" bind:checked={addConsole} disabled={busy} aria-describedby="u-new-console-hint" /><span class="sr-only">{t('users.add.console')}</span></label>
            <span class="hint" id="u-new-console-hint">{addConsole ? t('users.add.consoleOn') : t('users.add.consoleOff')}</span>
          </div>
          {#if addConsole}
            <PasswordPair prefix="u-new" label={t('users.add.password')} userName={addName} {minimum} bind:password={addPassword} bind:again={addAgain} bind:leaked={addLeaked} {issues} passwordField="add" disabled={busy} />
            <span>{t('users.add.change')}</span>
            <div class="stack">
              <label class="opt"><input type="checkbox" role="switch" class="sw" bind:checked={addChange} disabled={busy} aria-describedby="u-new-change-hint" /><span class="sr-only">{t('users.add.change')}</span></label>
              <span class="hint" id="u-new-change-hint">{addChange ? t('users.add.changeOn') : t('users.add.changeOff')}</span>
            </div>
          {/if}
          <span></span>
          <div class="tb">
            <button type="button" class="pri" disabled={busy} onclick={add}>{working === 'add' ? t('busy.adding') : t('users.add.save')}</button>
            <button type="button" disabled={busy} onclick={() => { page.addingUser = false; clearSecrets(); issues = []; }}>{t('users.cancel')}</button>
          </div>
        </div>
      </div>
    {/if}

    {#if result?.at === 'add'}<ActionResult {outcome} tasks={false} />{/if}
  {/if}
</section>
