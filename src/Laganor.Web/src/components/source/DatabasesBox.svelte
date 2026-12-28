<script lang="ts">
  import type { DraftDatabase } from '../../lib/api/types';
  import { formatBytes } from '../../lib/format';
  import { i18n, t } from '../../lib/i18n.svelte';
  import type { SourceDraftState } from '../../lib/sourceDraft.svelte';
  import { changeScope, isSelected, selectionCounts, setAllDatabases, stateKey, systemDatabases, toggleDatabase, userDatabases, type Scope } from '../../lib/sourceForm';
  import Segmented from '../Segmented.svelte';

  interface Props {
    source: SourceDraftState;
  }

  let { source }: Props = $props();

  const form = $derived(source.form);
  const listing = $derived(source.databases);
  const all = $derived(listing?.databases ?? []);
  const users = $derived(userDatabases(all));
  const system = $derived(systemDatabases(all));
  const counts = $derived(selectionCounts(form, all));
  const detailLabel = $derived(listing?.detailLabel ?? null);
  const allOn = $derived(users.length > 0 && users.every((database) => isSelected(form, database)));
  const scopes = $derived<{ value: Scope; label: string }[]>([
    { value: 'all-user-databases', label: t('addSource.databases.all') },
    { value: 'explicit-list', label: t('addSource.databases.picked') }
  ]);

  function stateText(database: DraftDatabase): string {
    const key = `database.state.${stateKey(database.state)}`;
    return i18n.has(key) ? t(key) : (database.state ?? '');
  }

  function sizeText(database: DraftDatabase): string {
    return database.sizeBytes > 0 ? formatBytes(database.sizeBytes, i18n.language) : t('addSource.databases.sizeUnknown');
  }
</script>

<section class="box" aria-label={t('addSource.databases.label')}>
  <h2>{t('addSource.databases.title')}{#if listing !== null && listing.diagnostic == null}<span>{t('addSource.databases.count', { found: i18n.number(counts.found), selected: i18n.number(counts.selected) })}</span>{/if}</h2>
  <div class="f short">
    <span id="s-scope">{t('addSource.databases.scope')}</span>
    <Segmented fill name="s-scope" label={t('addSource.databases.scope')} options={scopes} value={form.scope} onchange={(value) => (source.form = changeScope(source.form, value, all))} />
  </div>
  {#if listing === null}
    <p class="msg sep">{source.busy === 'test' ? t('addSource.databases.loading') : t('addSource.databases.notListed')}</p>
  {:else if listing.diagnostic != null}
    <p class="msg err sep" role="alert">{listing.diagnostic.message}{#if listing.errorDetail}<span class="code mono">{listing.errorDetail}</span>{/if}</p>
  {:else if users.length === 0}
    <p class="msg sep">{t('addSource.databases.none')}</p>
  {:else}
    <table>
      <thead>
        <tr>
          <th scope="col">{t('addSource.databases.database')}</th>
          <th scope="col">{t('addSource.databases.state')}</th>
          <th scope="col" class="n">{t('addSource.databases.size')}</th>
          {#if detailLabel != null}<th scope="col">{detailLabel}</th>{/if}
          <th scope="col" class="n"><span class="allsw">{t('addSource.databases.backUp')}<input type="checkbox" role="switch" class="sw" aria-label={t('addSource.databases.backUpAll')} checked={allOn} onchange={(event) => (source.form = setAllDatabases(source.form, event.currentTarget.checked, all))} /></span></th>
        </tr>
      </thead>
      <tbody>
        {#each users as database (database.name)}
          <tr>
            <th scope="row" class="mono">{database.name}</th>
            <td class={{ 'tx-warn': !database.online }}>{stateText(database)}</td>
            <td class="n">{sizeText(database)}</td>
            {#if detailLabel != null}<td>{database.detailText ?? ''}</td>{/if}
            <td class="n"><input type="checkbox" role="switch" class="sw" aria-label={t('addSource.databases.backUpOne', { name: database.name })} checked={isSelected(form, database)} onchange={(event) => (source.form = toggleDatabase(source.form, database.name, event.currentTarget.checked))} /></td>
          </tr>
        {/each}
      </tbody>
    </table>
  {/if}
  <div class="swl sep">
    <label>
      <span>{system.length > 0 ? t('addSource.databases.systemNamed', { names: system.map((database) => database.name).join(', ') }) : t('addSource.databases.system')}</span>
      <input type="checkbox" role="switch" class="sw" checked={form.includeSystem} onchange={(event) => (source.form = { ...source.form, includeSystem: event.currentTarget.checked })} />
    </label>
  </div>
</section>
