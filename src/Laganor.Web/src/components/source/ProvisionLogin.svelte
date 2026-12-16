<script lang="ts">
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';

  interface Props {
    source: SourceDraftState;
  }

  let { source }: Props = $props();

  let open = $state(false);
  let adminUser = $state('sa');
  let adminPassword = $state('');
  let login = $state('');

  const result = $derived(source.provisioned);
  const failure = $derived(source.failure?.action === 'provision' ? source.failure.error : null);

  async function create(): Promise<void> {
    const done = await source.provision({ adminUserName: adminUser.trim(), adminPassword, loginName: login.trim() === '' ? null : login.trim() });
    adminPassword = '';
    if (done !== null && done.success) {
      open = false;
    }
  }
</script>

{#if open}
  <p class="msg sep">{t('addSource.provision.text')}</p>
  <div class="f provision">
    <label for="s-pvU">{t('addSource.provision.adminUser')}</label>
    <input id="s-pvU" type="text" class="mono" autocomplete="off" spellcheck="false" value={adminUser} oninput={(event) => (adminUser = event.currentTarget.value)} />
    <label for="s-pvP">{t('addSource.provision.adminPassword')}</label>
    <div class="stack">
      <input id="s-pvP" type="password" autocomplete="off" value={adminPassword} aria-describedby="s-pvP-hint" oninput={(event) => (adminPassword = event.currentTarget.value)} />
      <span id="s-pvP-hint" class="hint">{t('addSource.provision.adminHint')}</span>
    </div>
    <label for="s-pvL">{t('addSource.provision.login')}</label>
    <input id="s-pvL" type="text" class="mono" autocomplete="off" spellcheck="false" placeholder={source.form.userName.trim() === '' ? 'laganor_backup' : source.form.userName.trim()} value={login} oninput={(event) => (login = event.currentTarget.value)} />
  </div>
  <div class="row share-actions">
    <button type="button" class="pri" disabled={source.busy !== null || adminUser.trim() === ''} onclick={() => void create()}>{source.busy === 'provision' ? t('addSource.provision.creating') : t('addSource.provision.create')}</button>
    <button type="button" class="linkish" onclick={() => (open = false)}>{t('addSource.provision.cancel')}</button>
  </div>
{:else}
  <div class="row share-actions">
    <button type="button" class="linkish" disabled={source.busy !== null} onclick={() => (open = true)}>{t('addSource.provision.open')}</button>
  </div>
{/if}
{#if failure !== null}
  <p class="msg warn" role="status">{failure.title}</p>
{:else if result !== null}
  <p class="msg" role="status">
    {t(result.loginCreated ? 'addSource.provision.done' : 'addSource.provision.granted', { login: result.loginName, count: i18n.number(result.granted.length) })}
    {#if result.failed.length > 0}<span class="fix-line">{t('addSource.provision.failed', { databases: result.failed.map((f) => f.database).join(', ') })}</span>{/if}
  </p>
{/if}
