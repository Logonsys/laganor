<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { formatBytes } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { kindGuideFor } from '../../lib/kindGuide';
  import { redirectHostProblem, tunnelTo, type ConsoleLocation } from '../../lib/redirectAddress';
  import { fieldsBeforeAccount, missingFields } from '../../lib/targetAccount';
  import { hostKeySetting, type TargetDraftState } from '../../lib/targetDraft.svelte';
  import { isVisible } from '../../lib/targetForm';
  import TargetField from './TargetField.svelte';

  interface Props {
    target: TargetDraftState;
    part: 'fields' | 'account' | 'test';
    returned?: 'connected' | 'failed' | null;
    location?: ConsoleLocation;
  }

  let { target, part, returned = null, location = window.location }: Props = $props();

  const form = $derived(target.form);
  const kind = $derived(target.kind);
  const fields = $derived((kind?.description.fields ?? []).filter((field) => field.kind !== 'switch' && isVisible(field, form.values)));
  const switches = $derived((kind?.description.fields ?? []).filter((field) => field.kind === 'switch' && isVisible(field, form.values)));
  const test = $derived(target.test);
  const guide = $derived(kind === null ? null : kindGuideFor(form.kind, form.values, i18n.language));
  const hostKey = $derived(target.hostKey);
  const pinned = $derived(typeof form.values[hostKeySetting] === 'string' ? (form.values[hostKeySetting] as string) : '');
  const accountField = $derived(fields.find((field) => field.kind === 'authorization') ?? null);
  const firstPlain = $derived(fields.find((field) => !(field.kind === 'choice' && field.choices.length <= 3)) ?? null);
  const redirectUri = $derived(target.draft?.authorization?.redirectUri ?? `${window.location.origin}/api/v1/storage/${encodeURIComponent(form.kind)}/callback`);
  const connected = $derived(target.draft?.authorization?.connected === true);
  const failure = $derived(target.draft?.authorization?.failure ?? null);
  const missing = $derived(accountField === null ? [] : missingFields(fieldsBeforeAccount(fields), form, (name) => target.secretStored(name)));
  const account = $derived(accountField !== null && typeof form.values[accountField.name] === 'string' ? (form.values[accountField.name] as string) : '');
  const redirectProblem = $derived(redirectHostProblem(location.hostname));
  const tunnel = $derived(tunnelTo(location));

  let copied = $state(false);
  let testButton = $state<HTMLButtonElement | null>(null);
  let resultLine = $state<HTMLElement | null>(null);

  onMount(() => {
    const restored = (event: PageTransitionEvent): void => {
      if (event.persisted) {
        target.redirecting = false;
      }
    };
    window.addEventListener('pageshow', restored);
    if (returned !== null) {
      void tick().then(() => (part === 'test' && connected ? testButton : resultLine)?.focus());
    }
    return () => window.removeEventListener('pageshow', restored);
  });

  async function copyRedirect(): Promise<void> {
    try {
      await navigator.clipboard.writeText(redirectUri);
      copied = true;
      setTimeout(() => (copied = false), 2000);
    } catch {
      copied = false;
    }
  }

  function connect(): void {
    void target.connectAccount((url) => window.location.assign(url));
  }
</script>

{#snippet redirectWarning()}
  {#if redirectProblem !== null}
    <span class="warn">{redirectProblem === 'ip-address' ? t('addTarget.connection.redirectIpAddress', { port: tunnel.localPort }) : t('addTarget.connection.redirectLocalName', { host: location.hostname, port: tunnel.localPort })}</span>
    <code class="mono value">{tunnel.command}</code>
    <span class="hint">{t('addTarget.connection.redirectTunnel')}</span>
  {/if}
{/snippet}

<section class="box" aria-label={t('addTarget.connection.label')}>
  {#if kind === null}
    <p class="msg">{t('addTarget.connection.chooseKind')}</p>
  {:else if part === 'fields'}
    {#if guide !== null}
      <div class="kind-guide" role="note" aria-labelledby="t-guide-title">
        <p><strong id="t-guide-title">{t(`${guide.key}.title`)}</strong> <a href={guide.siteUrl} target="_blank" rel="noopener noreferrer">{guide.site}</a></p>
        <ol>
          {#each guide.steps as step (step)}<li>{t(`${guide.key}.step${step}`)}</li>{/each}
        </ol>
        <p><a href={guide.docsUrl} target="_blank" rel="noopener noreferrer">{t('addTarget.guide.more')}</a></p>
      </div>
    {/if}
    <div class="f">
      {#each fields.filter((item) => item.kind !== 'authorization') as field (field.name)}
        {#if accountField !== null && field === firstPlain}
          <span>{t('addTarget.connection.redirectAddress')}</span>
          <div class="stack">
            <span class="redirect"><code class="mono value">{redirectUri}</code><button type="button" onclick={() => void copyRedirect()}>{copied ? t('addTarget.connection.copied') : t('addTarget.connection.copy')}</button></span>
            <span class="hint">{t('addTarget.connection.redirectHint')}</span>
            <span class="hint">{t('addTarget.connection.redirectOrigin')}</span>
            {@render redirectWarning()}
          </div>
        {/if}
        <TargetField {target} {field} />
      {/each}
    </div>
    {#if switches.length > 0}
      <div class="swl sep">
        {#each switches as field (field.name)}
          <label><span>{field.label}</span><input type="checkbox" role="switch" class="sw" checked={form.values[field.name] === true} onchange={(event) => { target.form = { ...target.form, values: { ...target.form.values, [field.name]: event.currentTarget.checked } }; target.resetConnectionResults(); }} /></label>
        {/each}
      </div>
    {/if}
  {:else if part === 'account' && accountField !== null}
    <div class="f">
      <span>{accountField.label}</span>
          <div class="stack">
            {#if connected}
              <strong class="value" tabindex="-1" bind:this={resultLine}>{account === '' ? t('addTarget.connection.accountConnected') : t('addTarget.connection.accountConnectedAs', { account })}</strong>
            {/if}
            <div class="tb">
              <button type="button" class={{ pri: !connected }} disabled={target.busy !== null || target.redirecting || missing.length > 0} aria-describedby="t-account-state" onclick={connect}>
                {connected ? t('addTarget.connection.accountAgain') : t('addTarget.connection.accountConnect', { kind: kind.description.displayName })}
              </button>
            </div>
            <span id="t-account-state" class="stack">
              {#if target.busy === 'authorize' || target.redirecting}
                <span class="hint" role="status">{t('addTarget.connection.accountOpening')}</span>
              {:else if missing.length > 0}
                <span class="hint">{t('addTarget.connection.accountMissing', { fields: missing.map((item) => item.label).join(', ') })}</span>
              {:else if target.failure?.action === 'authorize'}
                <span class="error-line" role="alert">{target.failure.error.title}{#if target.failure.error.code}<span class="code mono">{target.failure.error.code}</span>{/if}</span>
              {:else if failure !== null}
                <span class="error-line" role="alert" tabindex="-1" bind:this={resultLine}>{t('addTarget.connection.accountFailed')} {failure.message}<span class="code mono">{failure.code}</span></span>
                {#if failure.fix}<span class="hint">{failure.fix}</span>{/if}
              {:else if connected && returned === 'connected'}
                <span class="hint" role="status">{t('addTarget.connection.accountNext')}</span>
              {:else}
                <span class="hint">{t('addTarget.connection.accountHint')}</span>
              {/if}
            </span>
            {#if accountField.hint}<span class="hint">{accountField.hint}</span>{/if}
            {#if !connected}{@render redirectWarning()}{/if}
          </div>
    </div>
  {:else}
    {#if hostKey !== null}
      <div class="hostkey sep" role="group" aria-labelledby="t-hostkey-title">
        <span id="t-hostkey-title" class="heading">{hostKey.pinned ? t('addTarget.connection.hostKeySame') : pinned !== '' ? t('addTarget.connection.hostKeyChanged') : t('addTarget.connection.hostKeyFirst')}</span>
        <dl>
          <dt>{t('addTarget.connection.hostKeyAlgorithm')}</dt>
          <dd class="mono">{hostKey.algorithm} ({i18n.number(hostKey.keyLength)})</dd>
          <dt>{t('addTarget.connection.hostKeyFingerprint')}</dt>
          <dd class="mono">{hostKey.fingerprint}</dd>
        </dl>
        <span class={{ warn: pinned !== '' && !hostKey.pinned, hint: pinned === '' || hostKey.pinned }}>{pinned !== '' && !hostKey.pinned ? t('addTarget.connection.hostKeyChangedText') : t('addTarget.connection.hostKeyCompare')}</span>
        {#if !hostKey.pinned}
          <div class="tb">
            <button type="button" disabled={target.busy !== null} onclick={() => void target.trustHostKey()}>{pinned !== '' ? t('addTarget.connection.hostKeyReplace') : t('addTarget.connection.hostKeyTrust')}</button>
            <button type="button" disabled={target.busy !== null} onclick={() => (target.hostKey = null)}>{t('addTarget.connection.hostKeyDismiss')}</button>
          </div>
        {/if}
      </div>
    {/if}
    <div class="testrow">
      <div class="tb"><button type="button" bind:this={testButton} disabled={target.busy !== null || form.kind === '' || (accountField !== null && !connected)} onclick={() => void target.testConnection()}>{t('addTarget.connection.test')}</button></div>
      <span role="status">
        {#if target.busy === 'test' || target.busy === 'host-key'}
          {t('addTarget.connection.testing')}
        {:else if target.failure?.action === 'test' || target.failure?.action === 'sync' || target.failure?.action === 'host-key'}
          <span class="tx-bad">{target.failure.error.title}</span>{#if target.failure.error.code}<span class="mono detail">{target.failure.error.code}</span>{/if}
        {:else if test !== null && test.success}
          {t('addTarget.connection.passed', { size: formatBytes(test.probeBytes, i18n.language), elapsed: t('unit.milliseconds', { count: i18n.number(test.elapsedMilliseconds) }) })}{#if test.freeBytes != null}{' '}{t('addTarget.connection.free', { size: formatBytes(test.freeBytes, i18n.language) })}{/if}
        {:else if test !== null}
          <span class="tx-bad">{test.diagnostic?.message ?? t('addTarget.connection.failed')}</span>{#if test.diagnostic?.fix}<span class="detail">{test.diagnostic.fix}</span>{/if}{#if test.detail}<span class="mono detail">{test.detail}</span>{/if}
          {#if test.diagnostic?.code === 'sftp.host-key-mismatch'}<span class="tb detail"><button type="button" disabled={target.busy !== null} onclick={() => void target.showHostKey()}>{t('addTarget.connection.hostKeyShow')}</button></span>{/if}
        {:else if hostKey !== null && !hostKey.pinned}
          <span class="hint">{t('addTarget.connection.hostKeyWaiting')}</span>
        {:else if accountField !== null && !connected}
          <span class="hint">{t('addTarget.connection.testAfterAccount')}</span>
        {:else}
          <span class="hint">{t('addTarget.connection.notTested')}</span>
        {/if}
      </span>
    </div>
  {/if}
</section>
