<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import { saveBlob } from '../../lib/download';
  import { describeError } from '../../lib/errors';
  import { t } from '../../lib/i18n.svelte';

  let busy = $state(false);
  let noteOf = $state<(() => string) | null>(null);
  let failureOf = $state<(() => string) | null>(null);

  async function exportConfiguration(): Promise<void> {
    busy = true;
    noteOf = null;
    failureOf = null;
    try {
      const response = await api.get<Blob>('/configuration/export', { blob: true });
      const name = response.fileName ?? 'laganor-configuration.json';
      saveBlob(name, response.data);
      noteOf = () => t('transfer.downloaded', { file: name });
    } catch (error) {
      failureOf = () => describeError(error, t).title;
    } finally {
      busy = false;
    }
  }
</script>

<section class="box" aria-label={t('transfer.title')}>
  <h2>{t('transfer.title')}</h2>
  <dl class="terms">
    <dt>{t('transfer.containsLabel')}</dt>
    <dd>{t('transfer.contains')}</dd>
    <dt>{t('transfer.secretsLabel')}</dt>
    <dd>{t('transfer.secrets')}</dd>
    <dt>{t('transfer.importLabel')}</dt>
    <dd>{t('transfer.import')}</dd>
  </dl>
  {#if failureOf !== null}<p class="msg err sep" role="alert">{failureOf()}</p>{/if}
  {#if noteOf !== null}<p class="msg sep" role="status">{noteOf()}</p>{/if}
  <div class="status-panel">
    <div class="tb"><button type="button" class="pri" disabled={busy} onclick={() => void exportConfiguration()}>{t('transfer.export')}</button></div>
    <span class="hint">{t('transfer.keepHint')}</span>
  </div>
</section>
