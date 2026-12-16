<script lang="ts">
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { ageInDays, tinyKeyId } from '../../lib/keys';
  import type { KeysPageState } from '../../lib/keysPage.svelte';
  import MonoText from '../MonoText.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: KeysPageState;
  }

  let { page }: Props = $props();

  const key = $derived(page.selected);
  const summary = $derived(page.summary.data);
  const now = $derived.by(() => (summary === null ? new Date(0) : new Date()));
  const protectionKey = $derived.by(() => {
    switch (summary?.vault.protector) {
      case 'dpapi':
        return 'keys.selected.protection.dpapi';
      case 'keyfile':
        return 'keys.selected.protection.keyfile';
      case 'env':
        return 'keys.selected.protection.env';
      case 'systemd':
        return 'keys.selected.protection.systemd';
      case 'aws-kms':
      case 'azure-key-vault':
      case 'hashicorp-transit':
      case 'gcp-kms':
        return 'keys.selected.protection.kms';
      default:
        return 'keys.selected.protection.other';
    }
  });
  const how = $derived.by(() => {
    switch (key?.createdHow) {
      case 'first-key':
        return t('keys.selected.how.first');
      case 'rotation':
        return t('keys.selected.how.rotation');
      case 'scheduled-rotation':
        return t('keys.selected.how.scheduled');
      case 'import':
        return t('keys.selected.how.import');
      default:
        return t('keys.selected.how.unknown');
    }
  });
  const by = $derived(key?.createdBy == null ? '' : key.createdBy === 'system' ? t('keys.events.system') : key.createdBy);
</script>

<section class="box" aria-label={t('keys.selected.title')}>
  <h2>{t('keys.selected.title')}{#if key !== null}<span>{tinyKeyId(key.id)}, {t(`key.state.${key.state}`).toLocaleLowerCase(i18n.language)}</span>{/if}</h2>
  {#if summary === null}
    <StateMessage status={page.summary.status} error={page.summary.error} />
  {:else if key === null}
    <p class="msg">{t('keys.table.none')}</p>
  {:else}
    <dl class="terms">
      <dt>{t('key.id')}</dt><dd class="mono">{key.id}</dd>
      <dt>{t('keys.selected.algorithm')}</dt><dd>{t('keys.selected.algorithmText')}</dd>
      <dt>{t('keys.selected.created')}</dt>
      <dd>
        <span class="mono">{formatUtcMinute(key.createdUtc)}</span>{by === '' ? `, ${how}` : `, ${t('keys.selected.by', { who: by, how })}`}
      </dd>
      <dt>{t('keys.selected.age')}</dt><dd>{i18n.plural('keys.selected.days', ageInDays(key.createdUtc, now))}</dd>
      <dt>{t('keys.selected.usedBy')}</dt>
      <dd>{key.sources === 0 && key.targets === 0 ? t('keys.selected.unused') : `${i18n.plural('keys.selected.sources', key.sources)}, ${i18n.plural('keys.selected.targets', key.targets)}`}</dd>
      <dt>{t('keys.selected.protection')}</dt>
      <dd><MonoText template={t(protectionKey)} values={{ account: page.machine.data?.account ?? '', keyFile: summary.vault.keyFilePath ?? '', variable: 'LAGANOR_VAULT_KEY', protector: summary.vault.protector, service: i18n.has(`keys.service.${summary.vault.protector}`) ? t(`keys.service.${summary.vault.protector}`) : summary.vault.protector, managedKey: summary.vault.managedKey ?? '', minutes: String(summary.vault.keyCacheMinutes ?? 0) }} />{#if summary.vault.keyBesideVault}<span class="sub tx-warn">{t('keys.selected.protection.beside')}</span>{/if}</dd>
    </dl>
  {/if}
</section>
