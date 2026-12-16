<script lang="ts">
  import type { Machine, SignInMode } from '../../lib/api/types';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor } from '../../lib/setup';
  import { connectionKey, type SourceDraftState } from '../../lib/sourceDraft.svelte';
  import MonoText from '../MonoText.svelte';
  import Segmented from '../Segmented.svelte';
  import SecretChoice from '../secrets/SecretChoice.svelte';
  import ProvisionLogin from './ProvisionLogin.svelte';

  interface Props {
    source: SourceDraftState;
    machine: Machine | null;
  }

  let { source, machine }: Props = $props();

  const form = $derived(source.form);
  const engine = $derived(source.engine);
  const modes = $derived<SignInMode[]>(engine?.signInModes ?? ['password']);
  const signInOptions = $derived<{ value: SignInMode; label: string }[]>(
    modes.map((mode) => ({
      value: mode,
      label:
        mode === 'service-account'
          ? t(machine?.operatingSystem === 'windows' ? 'addSource.connection.windowsAccount' : 'addSource.connection.serviceAccount')
          : (engine?.passwordSignInLabel ?? t('addSource.connection.userAndPassword'))
    }))
  );
  const showCertificateAuthority = $derived(engine?.certificateAuthoritySetting != null && form.encrypt && !form.acceptUnverified);
  const test = $derived(source.test);

  function update(patch: Partial<typeof form>): void {
    const before = connectionKey(source.form);
    source.form = { ...source.form, ...patch };
    if (connectionKey(source.form) !== before) {
      source.resetConnectionResults();
    }
  }
</script>

<section class="box" aria-label={t('addSource.connection.label')}>
  <h2>{t('addSource.connection.title')}</h2>
  <div class="f">
    <label for="s-host">{t('addSource.connection.host')}</label>
    <div class="row nowrap">
      <input id="s-host" type="text" class="mono grow" autocomplete="off" spellcheck="false" value={form.host} aria-invalid={issueFor(source.issues, 'host') !== null} oninput={(event) => update({ host: event.currentTarget.value })} />
      <label class="inline-label">{t('addSource.connection.port')}<input type="text" class="mono port" inputmode="numeric" autocomplete="off" value={form.port} aria-invalid={issueFor(source.issues, 'port') !== null} oninput={(event) => update({ port: event.currentTarget.value, portEdited: true })} /></label>
    </div>
    {#if issueFor(source.issues, 'host') !== null}<p class="error">{issueFor(source.issues, 'host')}</p>{/if}
    {#if issueFor(source.issues, 'port') !== null}<p class="error">{issueFor(source.issues, 'port')}</p>{/if}
    {#if modes.length > 1}
      <span id="s-auth">{t('addSource.connection.signIn')}</span>
      <div class="stack">
        <Segmented fill name="s-auth" label={t('addSource.connection.signIn')} options={signInOptions} value={form.signIn} describedby={engine?.permissionsHint != null ? 's-permissions' : undefined} onchange={(value: SignInMode) => update({ signIn: value })} />
        {#if engine?.permissionsHint != null}<span id="s-permissions" class="hint">{engine.permissionsHint}</span>{/if}
      </div>
    {/if}
    {#if form.signIn === 'service-account'}
      <span>{t('addSource.connection.runsAs')}</span>
      <span class="mono runs-as value">{machine?.account ?? ''}</span>
    {:else}
      <label for="s-user">{t('addSource.connection.userName')}</label>
      <input id="s-user" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.userName} aria-invalid={issueFor(source.issues, 'userName') !== null} oninput={(event) => update({ userName: event.currentTarget.value })} />
      {#if issueFor(source.issues, 'userName') !== null}<p class="error">{issueFor(source.issues, 'userName')}</p>{/if}
      <SecretChoice
        id="s-pw"
        label={t('addSource.connection.password')}
        choice={form.secret}
        issues={source.issues}
        prefix="secretReferences.password"
        storedHint={source.draft?.passwordReference != null && form.secret.mode === 'stored' ? t('secretChoice.replaceReference') : null}
        onchange={(secret) => update({ secret })}>
        {#snippet stored()}
          <input id="s-pw" type="password" autocomplete="new-password" value={form.password} aria-invalid={issueFor(source.issues, 'secretReferences.password') !== null} placeholder={source.passwordStored && source.draft?.passwordReference == null ? (source.editing === null || source.draft?.passwordSet === true ? t('addSource.connection.passwordStored') : t('editSource.passwordStored')) : ''} oninput={(event) => update({ password: event.currentTarget.value })} />
          {#if issueFor(source.issues, 'secretReferences.password') !== null}<span class="error-line">{issueFor(source.issues, 'secretReferences.password')}</span>{/if}
        {/snippet}
      </SecretChoice>
    {/if}
  </div>
  {#if engine?.supportsProvisioning && form.signIn === 'password'}
    <ProvisionLogin {source} />
  {/if}
  {#if engine?.supportsEncryptionChoice}
    <div class="swl sep">
      <label><span>{t('addSource.connection.encrypt')}</span><input type="checkbox" role="switch" class="sw" checked={form.encrypt} onchange={(event) => update({ encrypt: event.currentTarget.checked })} /></label>
      <label><span>{t('addSource.connection.acceptUnverified')}</span><input type="checkbox" role="switch" class="sw" checked={form.acceptUnverified} disabled={!form.encrypt} onchange={(event) => update({ acceptUnverified: event.currentTarget.checked })} /></label>
    </div>
  {/if}
  {#if showCertificateAuthority}
    <div class="f sep">
      <label for="s-ca">{t('addSource.connection.certificateAuthority')}</label>
      <div class="stack">
        <input id="s-ca" type="text" class="mono" autocomplete="off" spellcheck="false" value={form.certificateAuthorityPath} aria-invalid={issueFor(source.issues, 'certificateAuthorityPath') !== null} oninput={(event) => update({ certificateAuthorityPath: event.currentTarget.value })} />
        <span class="hint">{engine?.certificateAuthorityRequiredForVerification ? t('addSource.connection.certificateAuthorityRequired') : t('addSource.connection.certificateAuthorityOptional')}</span>
      </div>
      {#if issueFor(source.issues, 'certificateAuthorityPath') !== null}<p class="error">{issueFor(source.issues, 'certificateAuthorityPath')}</p>{/if}
    </div>
  {/if}
  <div class="testrow sep">
    <div class="tb"><button type="button" disabled={source.busy !== null || form.engine === ''} onclick={() => void source.testConnection()}>{source.busy === 'test' ? t('addTarget.connection.testing') : t('addSource.connection.test')}</button></div>
    <span role="status">
      {#if source.busy === 'test'}
        {t('addSource.connection.testing')}
      {:else if source.failure?.action === 'test' || source.failure?.action === 'sync'}
        <span class="tx-bad">{source.failure.error.title}</span>{#if source.failure.error.code}<span class="mono detail">{source.failure.error.code}</span>{/if}
      {:else if test !== null && test.success}
        <MonoText
          template={t('addSource.connection.connected', { product: test.productName ?? engine?.displayName ?? '', elapsed: t('unit.milliseconds', { count: i18n.number(test.elapsedMilliseconds) }) })}
          values={{ version: test.productVersion ?? '', login: test.loginName ?? '' }} />
      {:else if test !== null}
        <span class="tx-bad">{test.diagnostic?.message ?? t('addSource.connection.failed')}</span>{#if test.detail}<span class="mono detail">{test.detail}</span>{/if}
      {:else}
        <span class="hint">{t('addSource.connection.notTested')}</span>
      {/if}
    </span>
  </div>
</section>
