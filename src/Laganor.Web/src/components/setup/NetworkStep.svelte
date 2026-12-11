<script lang="ts">
  import { tick } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import { ApiError } from '../../lib/api/client';
  import type { NetworkChangeResult, NetworkConfiguration, NetworkPreview, NetworkValueSource } from '../../lib/api/types';
  import { describeError } from '../../lib/errors';
  import { t } from '../../lib/i18n.svelte';
  import { firstIssueField, issueFor, issuesFromError, type FieldIssue } from '../../lib/setup';
  import type { WizardState } from '../../lib/wizard.svelte';
  import MonoText from '../MonoText.svelte';
  import Segmented from '../Segmented.svelte';

  interface Props {
    wizard: WizardState;
  }

  let { wizard }: Props = $props();

  type Reach = 'local' | 'network' | 'proxy';
  type Certificate = 'self-signed' | 'provided';

  let configuration = $state<NetworkConfiguration | null>(null);
  let reach = $state<Reach>('local');
  let address = $state('localhost');
  let port = $state('8443');
  let certificate = $state<Certificate>('self-signed');
  let certificatePath = $state('');
  let keyPath = $state('');
  let passwordFile = $state('');
  let proxies = $state('');
  let preview = $state<NetworkPreview | null>(null);
  let previewing = $state(false);
  let issues = $state<FieldIssue[]>([]);
  let failure = $state<string | null>(null);
  let busy = $state(false);
  let result = $state<NetworkChangeResult | null>(null);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let sequence = 0;
  let attempted = false;

  const enabled = $derived(wizard.progress !== null);
  const boxState = $derived(wizard.stepState(6));
  const locked = (source: NetworkValueSource | undefined): boolean => source === 'environment' || source === 'bootstrap-file';
  const listenLocked = $derived(locked(configuration?.sources.listen));
  const tlsLocked = $derived(locked(configuration?.sources.tlsMode));
  const filesLocked = $derived(locked(configuration?.sources.certificatePath) || locked(configuration?.sources.keyPath) || locked(configuration?.sources.passwordFile));
  const proxiesLocked = $derived(locked(configuration?.sources.knownProxies) || locked(configuration?.sources.knownNetworks));
  const lockText = (source: NetworkValueSource | undefined): string => (source === 'bootstrap-file' ? t('wizard.network.lockedFile') : t('wizard.network.lockedEnvironment'));
  const tlsNone = $derived(configuration?.certificate === 'none' && tlsLocked);
  const fingerprint = $derived(preview?.fingerprintSha256 ?? configuration?.certificateInfo?.fingerprintSha256 ?? null);
  const url = $derived(preview?.url ?? configuration?.url ?? '');

  const reachOptions = $derived<{ value: Reach; label: string }[]>([
    { value: 'local', label: t('wizard.network.local') },
    { value: 'network', label: t('wizard.network.network') },
    { value: 'proxy', label: t('wizard.network.proxy') }
  ]);
  const certificateOptions = $derived<{ value: Certificate; label: string }[]>([
    { value: 'self-signed', label: t('wizard.network.selfSigned') },
    { value: 'provided', label: t('wizard.network.provided') }
  ]);

  function request(): Record<string, unknown> {
    return {
      reach,
      address: address.trim(),
      port: Number(port),
      certificate,
      certificatePath: certificate === 'provided' ? certificatePath.trim() : null,
      keyPath: certificate === 'provided' ? keyPath.trim() : null,
      passwordFile: certificate === 'provided' ? passwordFile.trim() : null,
      trustedProxies: reach === 'proxy' ? proxies.split(',').map((value) => value.trim()).filter((value) => value !== '') : []
    };
  }

  async function load(): Promise<void> {
    try {
      const response = await api.get<NetworkConfiguration>('/system/network');
      configuration = response.data;
      reach = (['local', 'network', 'proxy'] as const).find((value) => value === response.data.reach) ?? 'local';
      address = response.data.address;
      port = String(response.data.port);
      certificate = response.data.certificate === 'provided' ? 'provided' : 'self-signed';
      certificatePath = response.data.certificatePath ?? '';
      keyPath = response.data.keyPath ?? '';
      passwordFile = response.data.passwordFile ?? '';
      proxies = response.data.trustedProxies.join(', ');
      schedulePreview();
    } catch (error) {
      failure = describeError(error, t).title;
    }
  }

  function schedulePreview(): void {
    if (timer !== null) {
      clearTimeout(timer);
    }
    previewing = true;
    timer = setTimeout(() => void runPreview(), 350);
  }

  async function runPreview(): Promise<void> {
    const current = ++sequence;
    try {
      const response = (await api.post<NetworkPreview>('/system/network/preview', request())).data;
      if (current === sequence) {
        preview = response;
        issues = [];
      }
    } catch (error) {
      if (current === sequence) {
        preview = null;
        issues = issuesFromError(error);
      }
    } finally {
      if (current === sequence) {
        previewing = false;
      }
    }
  }

  async function save(): Promise<void> {
    if (configuration === null) {
      return;
    }
    busy = true;
    failure = null;
    result = null;
    try {
      const response = await api.put<NetworkChangeResult>('/system/network', request(), { ifMatch: configuration.version });
      result = response.data;
      configuration = response.data.configuration;
      await wizard.refresh();
    } catch (error) {
      issues = issuesFromError(error);
      failure = issues.length > 0 ? null : describeError(error, t).title;
      if (error instanceof ApiError && error.status === 412) {
        await load();
      }
      await tick();
      const field = firstIssueField(issues, ['address', 'port', 'trustedProxies', 'certificate', 'certificatePath', 'keyPath', 'passwordFile']);
      if (field !== null) {
        document.getElementById(`w-net-${field}`)?.focus();
      }
    } finally {
      busy = false;
    }
  }

  $effect(() => {
    if (enabled && !attempted) {
      attempted = true;
      void load();
    }
  });

  const describedBy = (field: string, hint?: string): string | undefined =>
    [hint, issueFor(issues, field) === null ? undefined : `w-net-${field}-error`].filter((value) => value !== undefined).join(' ') || undefined;
</script>

<section class="box wide" id="step-6" aria-label={t('wizard.network.label')}>
  <h2>{t('wizard.network.title')}<span>{t(`wizard.boxState.${boxState}`)}</span></h2>
  <div class="f">
    <span id="w-net">{t('wizard.network.reachable')}</span>
    <div class="stack">
      <fieldset class="plain" disabled={!enabled || listenLocked || busy}>
        <Segmented fill name="w-net-reach" label={t('wizard.network.reachable')} options={reachOptions} value={reach} onchange={(value) => { reach = value; if (value === 'local') { address = 'localhost'; } else if (address === 'localhost') { address = '*'; } schedulePreview(); }} />
      </fieldset>
      {#if listenLocked}<span class="hint">{lockText(configuration?.sources.listen)}</span>{/if}
      {#if !enabled}<span class="hint">{t('wizard.time.afterAdmin')}</span>{/if}
    </div>
    <label for="w-net-address">{t('wizard.network.address')}</label>
    <div class="stack">
      <div class="row">
        <input id="w-net-address" type="text" class="mono addr" spellcheck="false" autocapitalize="none" bind:value={address} oninput={schedulePreview} disabled={!enabled || listenLocked || busy} aria-invalid={issueFor(issues, 'address') !== null} aria-describedby={describedBy('address')} />
        <input id="w-net-port" type="text" inputmode="numeric" class="mono port" aria-label={t('wizard.network.port')} bind:value={port} oninput={schedulePreview} disabled={!enabled || listenLocked || busy} aria-invalid={issueFor(issues, 'port') !== null} aria-describedby={describedBy('port')} />
      </div>
      <span class="hint mono" aria-live="polite">{previewing ? t('wizard.network.checking') : url}</span>
    </div>
    {#if issueFor(issues, 'address') !== null}<p class="error" id="w-net-address-error">{issueFor(issues, 'address')}</p>{/if}
    {#if issueFor(issues, 'port') !== null}<p class="error" id="w-net-port-error">{issueFor(issues, 'port')}</p>{/if}
    {#if reach === 'proxy'}
      <label for="w-net-trustedProxies">{t('wizard.network.proxies')}</label>
      <div class="stack">
        <input id="w-net-trustedProxies" type="text" class="mono" spellcheck="false" bind:value={proxies} oninput={schedulePreview} disabled={!enabled || proxiesLocked || busy} aria-invalid={issueFor(issues, 'trustedProxies') !== null} aria-describedby={describedBy('trustedProxies', 'w-net-proxies-hint')} />
        <span class="hint" id="w-net-proxies-hint">{proxiesLocked ? lockText(configuration?.sources.knownProxies) : t('wizard.network.proxiesHint')}</span>
      </div>
      {#if issueFor(issues, 'trustedProxies') !== null}<p class="error" id="w-net-trustedProxies-error">{issueFor(issues, 'trustedProxies')}</p>{/if}
    {/if}
    <span id="w-cert">{t('wizard.network.certificate')}</span>
    <div class="stack">
      <fieldset class="plain" id="w-net-certificate" disabled={!enabled || tlsLocked || busy}>
        <Segmented fill name="w-net-certificate" label={t('wizard.network.certificate')} options={certificateOptions} value={certificate} onchange={(value) => { certificate = value; schedulePreview(); }} />
      </fieldset>
      {#if tlsLocked}<span class="hint">{lockText(configuration?.sources.tlsMode)}</span>{/if}
    </div>
    {#if issueFor(issues, 'certificate') !== null}<p class="error" id="w-net-certificate-error">{issueFor(issues, 'certificate')}</p>{/if}
    {#if certificate === 'provided' && !tlsNone}
      <label for="w-net-certificatePath">{t('wizard.network.certificateFile')}</label>
      <input id="w-net-certificatePath" type="text" class="mono" spellcheck="false" bind:value={certificatePath} oninput={schedulePreview} disabled={!enabled || filesLocked || busy} aria-invalid={issueFor(issues, 'certificatePath') !== null} aria-describedby={describedBy('certificatePath', 'w-net-files-hint')} />
      {#if issueFor(issues, 'certificatePath') !== null}<p class="error" id="w-net-certificatePath-error">{issueFor(issues, 'certificatePath')}</p>{/if}
      <label for="w-net-keyPath">{t('wizard.network.keyFile')}</label>
      <input id="w-net-keyPath" type="text" class="mono" spellcheck="false" bind:value={keyPath} oninput={schedulePreview} disabled={!enabled || filesLocked || busy} aria-describedby={describedBy('keyPath', 'w-net-files-hint')} />
      <label for="w-net-passwordFile">{t('wizard.network.passwordFile')}</label>
      <div class="stack">
        <input id="w-net-passwordFile" type="text" class="mono" spellcheck="false" bind:value={passwordFile} oninput={schedulePreview} disabled={!enabled || filesLocked || busy} aria-describedby={describedBy('passwordFile', 'w-net-files-hint')} />
        <span class="hint" id="w-net-files-hint">{filesLocked ? lockText(configuration?.sources.certificatePath) : t('wizard.network.filesHint')}</span>
      </div>
    {/if}
    <span>{t('wizard.network.fingerprint')}</span>
    <span class="value mono path">{tlsNone ? t('wizard.network.noCertificate') : (fingerprint ?? '')}</span>
  </div>
  {#if enabled}
    <div class="status-panel">
      {#if failure !== null}<p class="msg err" role="alert">{failure}</p>{/if}
      {#if result !== null}
        <p class="msg" role="status">
          {#if result.rebinding}
            <MonoText template={t('wizard.network.moved')} values={{ url: result.url }} /> <a href={result.url} rel="external">{t('wizard.network.open')}</a>
          {:else}
            <MonoText template={t('wizard.network.applied')} values={{ url: result.url }} />
          {/if}
        </p>
      {/if}
      <div class="tb"><button type="button" class="pri" disabled={busy || configuration === null || (issues.length > 0 && !previewing)} onclick={() => void save()}>{t('wizard.network.save')}</button></div>
    </div>
  {/if}
  <p class="msg sep">{t('wizard.network.text')}</p>
</section>
