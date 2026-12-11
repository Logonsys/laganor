<script lang="ts">
  import { api } from '../../lib/app.svelte';
  import type { Session } from '../../lib/api/types';
  import { errorOutcome } from '../../lib/errors';
  import { doneOf, type OutcomeOf } from '../../lib/actionResult';
  import ActionResult from '../ActionResult.svelte';
  import { formatUtcMinute } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { browserText } from '../../lib/users';
  import type { UsersPageState } from '../../lib/usersPage.svelte';
  import StateMessage from '../StateMessage.svelte';

  interface Props {
    page: UsersPageState;
    onchanged: () => Promise<void>;
  }

  let { page, onchanged }: Props = $props();

  const kit = { t, plural: i18n.plural };
  const sessions = $derived(page.sessions.data);

  let ending = $state<Session | null>(null);
  let busy = $state(false);
  let resultOf = $state<OutcomeOf | null>(null);
  const outcome = $derived(resultOf === null ? null : resultOf());

  async function end(): Promise<void> {
    const target = ending;
    if (target === null) {
      return;
    }
    busy = true;
    resultOf = null;
    const user = target.userName ?? '';
    const from = target.sourceAddress ?? '';
    try {
      await api.delete(`/sessions/${encodeURIComponent(target.id)}`);
      resultOf = doneOf(() => t('users.result.ended'), () => t('users.sessions.ended', { user, from }));
      ending = null;
      await onchanged();
    } catch (error) {
      resultOf = errorOutcome(() => t('users.result.notEnded'), error, t);
    } finally {
      busy = false;
    }
  }
</script>

<section class="box wide" aria-label={t('users.sessions.title')}>
  <h2>{t('users.sessions.title')}<span>{t('users.sessions.aside')}</span></h2>
  {#if sessions === null}
    <StateMessage status={page.sessions.status} error={page.sessions.error} />
  {:else}
    {#if sessions.length === 0}
      <p class="msg">{t('users.sessions.none')}</p>
    {:else}
      <table class="sessions">
        <thead>
          <tr>
            <th scope="col">{t('users.sessions.col.user')}</th>
            <th scope="col">{t('users.sessions.col.since')}</th>
            <th scope="col">{t('users.sessions.col.last')}</th>
            <th scope="col">{t('users.sessions.col.from')}</th>
            <th scope="col">{t('users.sessions.col.browser')}</th>
            <th scope="col"><span class="sr-only">{t('users.sessions.col.actions')}</span></th>
          </tr>
        </thead>
        <tbody>
          {#each sessions as entry (entry.id)}
            <tr>
              <th scope="row" class="mono">{entry.userName ?? ''}</th>
              <td class="mono">{formatUtcMinute(entry.createdUtc)}</td>
              <td class="mono">{formatUtcMinute(entry.lastSeenUtc)}</td>
              <td class="mono">{entry.sourceAddress ?? t('users.notApplicable')}</td>
              <td class="wrap" title={entry.userAgent ?? undefined}>{browserText(entry, kit)}</td>
              <td>{#if !entry.current}<button type="button" class="linkish acc" disabled={busy} onclick={() => { ending = entry; resultOf = null; }}>{t('users.sessions.end')}</button>{/if}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
    {#if ending !== null}
      <div class="confirm-bar inbox" role="alertdialog" aria-labelledby="s-end-title">
        <div class="stack">
          <strong id="s-end-title">{t('users.sessions.question', { user: ending.userName ?? '', from: ending.sourceAddress ?? t('users.notApplicable') })}</strong>
          <span>{t('users.sessions.consequence')}</span>
        </div>
        <div class="tb">
          <button type="button" class="pri" disabled={busy} onclick={() => void end()}>{busy ? t('users.busy.end') : t('users.sessions.confirm')}</button>
          <button type="button" disabled={busy} onclick={() => (ending = null)}>{t('users.keep')}</button>
        </div>
      </div>
    {/if}
    <ActionResult {outcome} tasks={false} />
  {/if}
</section>
