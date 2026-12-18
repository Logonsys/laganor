<script lang="ts">
  import { onDestroy } from 'svelte';
  import Segmented from '../Segmented.svelte';
  import { saveText } from '../../lib/download';
  import { t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import { moveShareFolder, type ShareAccount, type ShareForm } from '../../lib/sourceForm';

  interface Props {
    source: SourceDraftState;
    server: string;
  }

  let { source, server }: Props = $props();

  const waitLimit = 15 * 60 * 1000;
  const waitStep = 5000;

  const form = $derived(source.form);
  const share = $derived(form.share);
  const test = $derived(source.shareTest);
  const script = $derived(source.shareScript);
  let again = $state(false);
  const known = $derived(share.passwordStored && script === null && !share.manual && !again);
  const accounts = $derived([
    { value: 'local-user' as ShareAccount, label: t('addSource.staging.share.account.local-user') },
    { value: 'existing-account' as ShareAccount, label: t('addSource.staging.share.account.existing-account') }
  ]);

  let waiting = $state(false);
  let timer: ReturnType<typeof setInterval> | null = null;

  function set(patch: Partial<ShareForm>): void {
    source.form = { ...source.form, share: { ...source.form.share, ...patch }, stagingEdited: true };
    source.shareTest = null;
  }

  let rootBefore: string | null = null;

  function moveFolder(): void {
    if (rootBefore !== null && rootBefore !== source.form.share.root) {
      source.form = { ...source.form, stagingServer: moveShareFolder(source.form.stagingServer, rootBefore, source.form.share.root) };
    }
    rootBefore = null;
  }

  function stopWaiting(): void {
    waiting = false;
    if (timer !== null) {
      clearInterval(timer);
      timer = null;
    }
  }

  function startWaiting(): void {
    stopWaiting();
    waiting = true;
    const started = Date.now();
    timer = setInterval(() => {
      if (Date.now() - started > waitLimit) {
        stopWaiting();
        return;
      }
      void source.testShare(true).then((reached) => {
        if (reached) {
          stopWaiting();
        }
      });
    }, waitStep);
  }

  onDestroy(stopWaiting);

  async function download(): Promise<void> {
    const created = await source.createShareScript(share.account);
    if (created !== null) {
      saveText(created.fileName, '\uFEFF' + created.script, 'text/plain');
      startWaiting();
    }
  }

  async function testNow(): Promise<void> {
    stopWaiting();
    await source.testShare();
  }

  const reached = $derived(
    test?.success === true
      ? t('addSource.staging.share.reached', {
          dialect: test.dialect ?? '',
          encryption: test.isEncrypted ? t('addSource.staging.share.encrypted') : t('addSource.staging.share.unencrypted')
        })
      : null
  );
</script>

<div class="f sep">
  <label for="s-shF">{t('addSource.staging.share.folder', { server })}</label>
  <div class="stack">
    <input id="s-shF" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.stagingServer} aria-describedby="s-shF-hint" aria-invalid={issueFor(source.issues, 'stagingServer') !== null} oninput={(event) => (source.form = { ...source.form, stagingServer: event.currentTarget.value, stagingEdited: true })} />
    <span id="s-shF-hint" class="hint">{t('addSource.staging.share.folderHint')}</span>
  </div>
  {#if issueFor(source.issues, 'stagingServer') !== null}<p class="error">{issueFor(source.issues, 'stagingServer')}</p>{/if}
  {#if share.manual}
    <label for="s-shH">{t('addSource.staging.share.host')}</label>
    <div class="row nowrap">
      <input id="s-shH" type="text" class="mono grow" autocomplete="off" spellcheck="false" value={share.host} aria-invalid={issueFor(source.issues, 'shareHost') !== null} oninput={(event) => set({ host: event.currentTarget.value })} />
      <label class="inline-label">{t('addSource.staging.share.name')}<input type="text" class="mono" autocomplete="off" spellcheck="false" value={share.name} aria-invalid={issueFor(source.issues, 'shareName') !== null} oninput={(event) => set({ name: event.currentTarget.value })} /></label>
    </div>
    {#if issueFor(source.issues, 'shareHost') !== null}<p class="error">{issueFor(source.issues, 'shareHost')}</p>{/if}
    {#if issueFor(source.issues, 'shareName') !== null}<p class="error">{issueFor(source.issues, 'shareName')}</p>{/if}
  {/if}
  {#if share.manual || !known}
    <label for="s-shR">{t('addSource.staging.share.root', { server })}</label>
    <input id="s-shR" type="text" class="mono" autocomplete="off" spellcheck="false" value={share.root} aria-invalid={issueFor(source.issues, 'shareRoot') !== null} onfocus={() => (rootBefore = share.root)} oninput={(event) => set({ root: event.currentTarget.value })} onblur={moveFolder} />
    {#if issueFor(source.issues, 'shareRoot') !== null}<p class="error">{issueFor(source.issues, 'shareRoot')}</p>{/if}
  {/if}
  {#if !share.manual && !known}
    <span id="s-shA">{t('addSource.staging.share.account')}</span>
    <Segmented fill name="s-shA" label={t('addSource.staging.share.account')} options={accounts} value={share.account} disabled={source.busy !== null} onchange={(value: ShareAccount) => set({ account: value, user: value === 'local-user' ? 'laganor-staging' : '', domain: value === 'local-user' ? (source.staging?.serverMachine ?? '') : '', password: '', passwordStored: false })} />
  {/if}
  {#if share.manual || (!known && share.account === 'existing-account')}
    <label for="s-shU">{t('addSource.staging.share.user')}</label>
    <div class="stack">
      <input id="s-shU" type="text" class="mono" autocomplete="off" spellcheck="false" value={share.user} aria-describedby="s-shU-hint" aria-invalid={issueFor(source.issues, 'shareUser') !== null} oninput={(event) => set({ user: event.currentTarget.value })} />
      <span id="s-shU-hint" class="hint">{t('addSource.staging.share.userHint')}</span>
    </div>
    {#if issueFor(source.issues, 'shareUser') !== null}<p class="error">{issueFor(source.issues, 'shareUser')}</p>{/if}
    <label for="s-shP">{t('addSource.staging.share.password')}</label>
    <div class="stack">
      <input id="s-shP" type="password" autocomplete="new-password" value={share.password} aria-describedby="s-shP-hint" placeholder={share.passwordStored ? t('addSource.connection.passwordStored') : ''} oninput={(event) => set({ password: event.currentTarget.value })} />
      <span id="s-shP-hint" class="hint">{t('addSource.staging.share.passwordHint')}</span>
    </div>
  {/if}
</div>

{#if known}
  <p class="msg">{t('addSource.staging.share.ready', { server })}</p>
{/if}

<div class="row share-actions">
  {#if share.manual || known}
    <button type="button" class="pri" disabled={source.busy !== null} onclick={() => void testNow()}>{source.busy === 'share' ? t('addSource.staging.share.testing') : t('addSource.staging.share.test')}</button>
  {:else}
    <button type="button" class="pri" disabled={source.busy !== null || (share.account === 'existing-account' && (share.user.trim() === '' || (share.password === '' && !share.passwordStored)))} onclick={() => void download()}>{t('addSource.staging.share.download', { server })}</button>
    {#if script !== null}
      <button type="button" disabled={source.busy !== null} onclick={() => void testNow()}>{source.busy === 'share' ? t('addSource.staging.share.testing') : t('addSource.staging.share.test')}</button>
    {/if}
  {/if}
  {#if known}
    <button type="button" class="linkish" onclick={() => { again = true; set({ account: 'local-user', user: 'laganor-staging', domain: source.staging?.serverMachine ?? '', password: '' }); }}>{t('addSource.staging.share.again')}</button>
  {/if}
  <button type="button" class="linkish" onclick={() => set(share.manual ? { manual: false, account: 'local-user', user: 'laganor-staging', domain: source.staging?.serverMachine ?? '', password: '', passwordStored: false } : { manual: true, account: 'existing-account', domain: '', user: '', password: '', passwordStored: false })}>{share.manual ? t('addSource.staging.share.scripted') : t('addSource.staging.share.existing')}</button>
</div>

{#if script !== null && !share.manual}
  <div class="share-script">
    <p>{t('addSource.staging.share.run', { server })}</p>
    <span class="hint">{t('addSource.staging.share.what')}</span>
    <ol>
      {#each script.steps as step (step)}
        <li>{step}</li>
      {/each}
    </ol>
    {#if share.account === 'local-user'}<span class="hint">{t('addSource.staging.share.scriptHolds')}</span>{/if}
  </div>
{/if}

{#if reached !== null}
  <p class="msg share-status" role="status">{reached}</p>
{:else if test !== null && !test.success && !waiting}
  <p class="msg warn share-status" role="status">{test.text}{#if test.fix != null}<span class="fix-line">{test.fix}</span>{/if}</p>
{:else if waiting}
  <p class="msg share-status" role="status">{t('addSource.staging.share.waiting', { server })}</p>
{/if}
