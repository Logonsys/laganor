<script lang="ts">
  import Box from '../components/Box.svelte';
  import FlashResult from '../components/FlashResult.svelte';
  import PaneHeader from '../components/PaneHeader.svelte';
  import { session } from '../lib/app.svelte';
  import { useShell } from '../lib/context';
  import { formatBytes } from '../lib/format';
  import { i18n, t } from '../lib/i18n.svelte';
  import { storageKindName } from '../lib/names';
  import { allows } from '../lib/permissions';
  import { hrefFor, paths } from '../lib/router.svelte';
  import { targetTone, type Tone } from '../lib/tone';

  const data = useShell();
  const hostName = $derived(data.system.data?.hostName ?? t('tree.server'));
  const targets = $derived([...(data.targets.data ?? [])].sort((a, b) => a.name.localeCompare(b.name)));
  const overview = $derived(new Map((data.overview.data?.targets ?? []).map((entry) => [entry.id, entry])));
  const warnings = $derived(data.overview.data?.warnings ?? []);
  const administrator = $derived(allows(session.role, 'administer'));
  const authorizationLost = typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('authorization-error') !== null;
  if (authorizationLost) {
    window.history.replaceState(window.history.state, '', window.location.pathname);
  }

  function state(id: string, enabled: boolean): { text: string; tone: Tone } {
    const tone = targetTone(id, warnings);
    if (tone === 'calm') {
      return { text: enabled ? t('state.ok') : t('tone.disabled'), tone: enabled ? 'calm' : 'none' };
    }
    return { text: t(`tone.${tone}`), tone };
  }
</script>

<PaneHeader
  crumbs={[{ label: hostName, href: paths.host }, { label: t('tree.storageTargets') }]}
  title={t('tree.storageTargets')}
  description={t('targets.description')}
  tabsLabel={t('targets.sections')}
  tabHref={paths.targetList}>
  {#snippet toolbar()}
    {#if administrator}<a class="button-link" href={paths.addTarget}>{t('targets.add')}</a>{/if}
  {/snippet}
</PaneHeader>

<div class="content boxes">
  <FlashResult />
  {#if authorizationLost}<p class="msg err wide" role="alert">{t('targets.authorizationLost')}<span class="fix-line">{t('targets.authorizationLostFix')}</span></p>{/if}
  <Box title={t('tree.storageTargets')} aside={i18n.number(targets.length)} wide status={data.targets.status} error={data.targets.error}>
    {#if targets.length === 0}
      <p class="msg">{t('host.noTargets')}{#if administrator} <a href={paths.addTarget}>{t('host.addFirstTarget')}</a>{/if}</p>
    {:else}
      <table>
        <thead>
          <tr>
            <th scope="col">{t('host.target')}</th>
            <th scope="col">{t('target.kind')}</th>
            <th scope="col">{t('host.state')}</th>
            <th scope="col" class="n">{t('copies.committed')}</th>
            <th scope="col" class="n">{t('protection.stored')}</th>
          </tr>
        </thead>
        <tbody>
          {#each targets as item (item.id)}
            {const status = $derived(state(item.id, item.enabled))}
            {const counts = $derived(overview.get(item.id))}
            <tr>
              <th scope="row"><a href={hrefFor({ name: 'target', id: item.id })}>{item.name || item.id}</a></th>
              <td>{storageKindName(item.kind, data.storageKinds.data)}</td>
              <td class="tx-{status.tone}">{status.text}</td>
              <td class="n">{counts === undefined ? '' : i18n.number(counts.committedCopies)}</td>
              <td class="n">{counts === undefined ? '' : formatBytes(counts.storedBytes, i18n.language)}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
  </Box>
</div>
