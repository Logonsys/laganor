<script lang="ts">
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { copiesElsewhere } from '../../lib/keys';
  import type { KeysPageState } from '../../lib/keysPage.svelte';
  import MonoText from '../MonoText.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: KeysPageState;
  }

  let { page }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const summary = $derived(page.summary.data);
  const account = $derived(page.machine.data?.account ?? '');
  const referenceBase = ['', 'api', 'v1', 'keys', 'reference', ''].join('/');
  const whereKey = $derived.by(() => {
    switch (summary?.vault.protector) {
      case 'dpapi':
        return 'keys.lost.where.dpapi';
      case 'keyfile':
        return 'keys.lost.where.keyfile';
      case 'env':
        return 'keys.lost.where.env';
      case 'systemd':
        return 'keys.lost.where.systemd';
      case 'aws-kms':
      case 'azure-key-vault':
      case 'hashicorp-transit':
      case 'gcp-kms':
        return 'keys.lost.where.kms';
      default:
        return 'keys.lost.where.other';
    }
  });
</script>

<section class="box" aria-label={t('keys.lost.title')}>
  <h2>{t('keys.lost.title')}</h2>
  {#if summary === null}
    <StateMessage status={page.summary.status} error={page.summary.error} />
  {:else}
    <dl class="terms">
      <dt>{t('keys.lost.whereLabel')}</dt>
      <dd><MonoText template={t(whereKey)} values={{ path: summary.vault.vaultPath, account, keyFile: summary.vault.keyFilePath ?? '', variable: 'LAGANOR_VAULT_KEY', protector: summary.vault.protector, service: i18n.has(`keys.service.${summary.vault.protector}`) ? t(`keys.service.${summary.vault.protector}`) : summary.vault.protector, managedKey: summary.vault.managedKey ?? '', minutes: String(summary.vault.keyCacheMinutes ?? 0) }} /></dd>
      <dt>{t('keys.lost.copiesLabel')}</dt>
      <dd>
        <div class="stack">
          {#each copiesElsewhere(summary, kit) as sentence, index (index)}<span class={{ 'tx-warn': sentence.tone === 'warn' }}>{sentence.text}</span>{/each}
        </div>
      </dd>
      <dt>{t('keys.lost.withoutLabel')}</dt>
      <dd>{t('keys.lost.without')}</dd>
      <dt>{t('keys.lost.withLabel')}</dt>
      <dd>{t('keys.lost.with')}</dd>
      <dt>{t('keys.lost.laganorLabel')}</dt>
      <dd>
        <div class="stack">
          <span>{t('keys.lost.laganor')}</span>
          <span class="row">
            <a href={`${referenceBase}encryption-format.md`} download>{t('keys.lost.format')}</a>
            <a href={`${referenceBase}decrypt_laganor_backup.py`} download>{t('keys.lost.script')}</a>
          </span>
          <span class="hint">{t('keys.lost.keepThem')}</span>
        </div>
      </dd>
      <dt>{t('keys.lost.proofLabel')}</dt>
      <dd>
        {#if summary.lastProof != null}
          <MonoText template={t('keys.lost.proof')} values={{ time: formatUtcMinute(summary.lastProof.finishedUtc), database: summary.lastProof.database, source: summary.lastProof.sourceName }} />
        {:else}
          {t('keys.lost.noProof')}
        {/if}
      </dd>
    </dl>
  {/if}
</section>
