<script lang="ts">
  import RetentionRule from '../RetentionRule.svelte';
  import { t } from '../../lib/i18n.svelte';
  import type { RetentionFields, RuleField } from '../../lib/retention';
  import { issueFor } from '../../lib/setup';
  import type { TargetDraftState } from '../../lib/targetDraft.svelte';

  interface Props {
    target: TargetDraftState;
  }

  let { target }: Props = $props();

  function set(patch: Partial<RetentionFields>): void {
    target.form = { ...target.form, ...patch };
  }
</script>

<section class="box" aria-label={t('addTarget.retention.label')}>
  <h2>{t('addTarget.retention.title')}<span>{t('addTarget.retention.aside')}</span></h2>
  <p class="msg">{t('addTarget.retention.intro')}</p>
  <RetentionRule id="t" fields={target.form} onchange={set} error={issueFor(target.issues, 'retention')} tierIssue={(key: RuleField) => issueFor(target.issues, `retention.${key}`)} />
  <p class="msg sep">{t('addTarget.retention.dependents')}</p>
</section>
