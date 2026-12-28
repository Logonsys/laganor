<script lang="ts">
  import type { ExternalSecret } from '../../lib/api/types';
  import { useShell } from '../../lib/context';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, failedOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { ownerRoute, secretLabel } from '../../lib/recovery';
  import { hrefFor } from '../../lib/router.svelte';
  import { externalState, referenceText } from '../../lib/secretSources';
  import type { SecretSourcesPageState } from '../../lib/secretSourcesPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: SecretSourcesPageState;
    administrator: boolean;
  }

  let { page, administrator }: Props = $props();

  const data = useShell();
  const secrets = $derived(page.secrets.data);
  const sourceNames = $derived(new Map((data.secretSources.data ?? []).map((source) => [source.id, source.name])));
  let busy = $state(false);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());

  function owner(secret: ExternalSecret): string {
    if (secret.ownerType == null || secret.ownerId == null) {
      return secret.secretName;
    }
    return t(`secretSources.owner.${secret.ownerType}`, { name: secret.ownerName ?? secret.ownerId });
  }

  function fieldText(secret: ExternalSecret): string {
    if (secret.ownerType == null || secret.ownerField == null) {
      return '';
    }
    return secretLabel(
      { ownerType: secret.ownerType, ownerId: secret.ownerId ?? '', ownerName: secret.ownerName ?? '', ownerKind: secret.ownerKind ?? '', field: secret.ownerField, present: true },
      data.storageKinds.data ?? [],
      t,
      i18n.has
    );
  }

  function ownerHref(secret: ExternalSecret): string | null {
    if (secret.ownerType == null || secret.ownerId == null) {
      return null;
    }
    return hrefFor(ownerRoute({ ownerType: secret.ownerType, ownerId: secret.ownerId, ownerName: '', ownerKind: '', field: '', present: true }));
  }

  async function refresh(): Promise<void> {
    busy = true;
    resultOf = null;
    try {
      const fresh = await page.refreshAll();
      const total = fresh.length;
      const failed = fresh.filter((secret) => externalState(secret) !== 'available').length;
      resultOf =
        failed === 0
          ? doneOf(() => t('secretSources.secrets.readTitle'), () => t('secretSources.secrets.refreshed'))
          : failedOf(() => t(failed === total ? 'secretSources.secrets.notReadTitle' : 'secretSources.secrets.partlyReadTitle'), () => t('secretSources.secrets.refreshFailed', { failed: i18n.number(failed), total: i18n.number(total) }));
    } catch (error) {
      resultOf = errorOutcome(() => t('secretSources.secrets.notReadTitle'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<section class="box wide" aria-label={t('secretSources.secrets.title')}>
  <h2>{t('secretSources.secrets.title')}<span>{t('secretSources.secrets.aside')}</span></h2>
  {#if secrets === null}
    <StateMessage status={page.secrets.status} error={page.secrets.error} />
  {:else}
    {#if secrets.length === 0}
      <p class="msg">{t('secretSources.secrets.none')}</p>
    {:else}
      <table class="external-secrets">
        <thead>
          <tr>
            <th scope="col">{t('secretSources.secrets.col.usedBy')}</th>
            <th scope="col">{t('secretSources.secrets.col.field')}</th>
            <th scope="col">{t('secretSources.secrets.col.source')}</th>
            <th scope="col">{t('secretSources.secrets.col.path')}</th>
            <th scope="col">{t('secretSources.secrets.col.state')}</th>
            <th scope="col">{t('secretSources.secrets.col.read')}</th>
          </tr>
        </thead>
        <tbody>
          {#each secrets as secret (secret.secretName)}
            {const state = $derived(externalState(secret))}
            {const href = $derived(ownerHref(secret))}
            <tr>
              <th scope="row" class="wrap">{#if href !== null}<a {href}>{owner(secret)}</a>{:else}{owner(secret)}{/if}</th>
              <td>{fieldText(secret)}</td>
              <td>{sourceNames.get(secret.sourceId) ?? secret.sourceId}</td>
              <td class="mono wrap">{referenceText(secret)}</td>
              {#if state === 'available'}
                <td>{secret.version == null ? t('secretSources.state.available') : t('secretSources.state.availableVersion', { version: secret.version })}</td>
              {:else if state === 'stale'}
                <td class="wrap tx-warn">{t('secretSources.state.stale', { reason: secret.errorMessage ?? secret.errorCode ?? '' })}</td>
              {:else if secret.lastAttemptUtc == null}
                <td>{t('secretSources.state.notReadYet')}</td>
              {:else}
                <td class="wrap tx-bad">{t('secretSources.state.unavailable', { reason: secret.errorMessage ?? secret.errorCode ?? '' })}</td>
              {/if}
              <td>{secret.fetchedUtc == null ? t('secretSources.read.never') : formatUtcMinute(secret.fetchedUtc)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
    {#if administrator && secrets.length > 0}
      <div class="tb pad sep">
        <button type="button" disabled={busy} onclick={() => void refresh()}>{busy ? t('secretSources.secrets.refreshing') : t('secretSources.secrets.refresh')}</button>
        <span class="hint">{t('secretSources.secrets.refreshHint')}</span>
      </div>
    {/if}
    <ActionResult {outcome} tasks={false} />
  {/if}
</section>
