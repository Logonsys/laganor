<script lang="ts">
  import type { CapabilityAnswer } from '../../lib/api/types';
  import { t } from '../../lib/i18n.svelte';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: UsersPageState;
  }

  let { page }: Props = $props();

  const rows = $derived(page.roles.data);

  function tone(answer: CapabilityAnswer): string {
    return answer === 'no' ? 'tx-none' : '';
  }
</script>

<section class="box" aria-label={t('users.roles.title')}>
  <h2>{t('users.roles.title')}<span>{t('users.roles.aside')}</span></h2>
  {#if rows === null}
    <StateMessage status={page.roles.status} error={page.roles.error} />
  {:else}
    <table class="roles">
      <thead>
        <tr>
          <th scope="col">{t('users.roles.action')}</th>
          <th scope="col">{t('role.viewer')}</th>
          <th scope="col">{t('role.operator')}</th>
          <th scope="col">{t('role.administrator')}</th>
        </tr>
      </thead>
      <tbody>
        {#each rows as row (row.id)}
          <tr>
            <th scope="row" class="wrap">{t(`users.roles.row.${row.id}`)}</th>
            <td class={tone(row.viewer)}>{t(`users.roles.answer.${row.viewer}`)}</td>
            <td class={tone(row.operator)}>{t(`users.roles.answer.${row.operator}`)}</td>
            <td class={tone(row.administrator)}>{t(`users.roles.answer.${row.administrator}`)}</td>
          </tr>
        {/each}
      </tbody>
    </table>
  {/if}
</section>
