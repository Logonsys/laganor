<script lang="ts">
  import ActionResult from '../ActionResult.svelte';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import { api } from '../../lib/app.svelte';
  import { saveBlob } from '../../lib/download';
  import { errorOutcome } from '../../lib/errors';
  import { t } from '../../lib/i18n.svelte';

  let busy = $state(false);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());

  async function create(): Promise<void> {
    busy = true;
    resultOf = null;
    try {
      const response = await api.post<Blob>('/system/support-bundle', undefined, { blob: true });
      const name = response.fileName ?? 'laganor-support.zip';
      saveBlob(name, response.data);
      resultOf = doneOf(() => t('support.createdTitle'), () => t('support.downloaded', { file: name }));
    } catch (error) {
      resultOf = errorOutcome(() => t('support.notCreatedTitle'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<section class="box" aria-label={t('support.title')}>
  <h2>{t('support.title')}</h2>
  <dl class="terms">
    <dt>{t('support.containsLabel')}</dt>
    <dd>{t('support.contains')}</dd>
    <dt>{t('support.leftOutLabel')}</dt>
    <dd>{t('support.leftOut')}</dd>
  </dl>
  <div class="status-panel">
    <div class="tb"><button type="button" class="pri" disabled={busy} onclick={() => void create()}>{busy ? t('support.creating') : t('support.create')}</button></div>
    <span class="hint">{t('support.checkHint')}</span>
  </div>
  <ActionResult {outcome} tasks={false} />
</section>
