<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { PreflightCheck } from '../lib/api/types';
  import { t } from '../lib/i18n.svelte';
  import { checkTone } from '../lib/sourceForm';

  interface Props {
    checks: readonly PreflightCheck[];
    result?: (check: PreflightCheck) => string;
    fix?: Snippet<[PreflightCheck]>;
    action?: Snippet<[PreflightCheck]>;
  }

  let { checks, result = (check) => t(`addSource.checks.status.${check.status}`), fix, action }: Props = $props();
</script>

<table class="checks">
  <colgroup>
    <col class="c-check" />
    <col class="c-result" />
    <col />
    <col />
    {#if action}<col class="c-action" />{/if}
  </colgroup>
  <thead>
    <tr>
      <th scope="col">{t('addSource.checks.check')}</th>
      <th scope="col">{t('addSource.checks.result')}</th>
      <th scope="col">{t('addSource.checks.detail')}</th>
      <th scope="col">{t('addSource.checks.fix')}</th>
      {#if action}<th scope="col"><span class="sr-only">{t('addSource.checks.action')}</span></th>{/if}
    </tr>
  </thead>
  <tbody>
    {#each checks as check, index (index)}
      {const tone = $derived(checkTone(check))}
      <tr>
        <th scope="row">{check.name}</th>
        <td class="tx-{tone} strong">{result(check)}</td>
        <td class="wrap">{check.detail}{#if check.technicalDetail && check.status === 'error'}<span class="sub mono">{check.technicalDetail}</span>{/if}</td>
        <td class="wrap fixcol">
          {#if fix}
            {@render fix(check)}
          {:else if check.fix}
            {check.fix}
          {/if}
        </td>
        {#if action}<td class="action">{@render action(check)}</td>{/if}
      </tr>
    {/each}
  </tbody>
</table>
