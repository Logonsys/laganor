<script lang="ts">
  import type { CheckVerdict } from '../lib/checkVerdict';
  import { i18n, t } from '../lib/i18n.svelte';

  interface Props {
    verdict: CheckVerdict;
    subject: 'source' | 'target';
  }

  let { verdict, subject }: Props = $props();

  const names = (list: readonly { name: string }[]): string => list.map((item) => item.name).join(', ');

  const headline = $derived.by(() => {
    switch (verdict.kind) {
      case 'outdated':
        return t('checks.verdict.outdated');
      case 'blocked':
        return i18n.plural(`checks.verdict.blocked.${subject}`, verdict.problems.length);
      case 'acknowledge':
        return i18n.plural('checks.verdict.acknowledge', verdict.pending.length);
      default:
        return verdict.acknowledged.length > 0 ? t('checks.verdict.readyAcknowledged') : t('checks.verdict.ready');
    }
  });

  const detail = $derived(
    verdict.kind === 'blocked' ? names(verdict.problems) : verdict.kind === 'acknowledge' ? names(verdict.pending) : ''
  );
</script>

<p class="msg verdict tx-{verdict.tone}" role="status"><strong>{headline}</strong>{detail === '' ? '' : ' ' + detail}</p>
