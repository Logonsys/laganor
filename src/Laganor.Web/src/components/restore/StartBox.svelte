<script lang="ts">
  import RichText from '../RichText.svelte';
  import KeyImport from './KeyImport.svelte';
  import ActionResult from '../ActionResult.svelte';
  import { session } from '../../lib/app.svelte';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { allows } from '../../lib/permissions';
  import { checkLine, checkTone, startBlocker, type RestoreKit } from '../../lib/restore';
  import type { RestorePageState } from '../../lib/restorePage.svelte';

  interface Props {
    page: RestorePageState;
    locked: boolean;
  }

  let { page, locked }: Props = $props();

  const kit: RestoreKit = { t, plural: (key, count, params) => i18n.plural(key, count, params), number: (value) => i18n.number(value), get language() { return i18n.language; } };
  const evaluation = $derived(page.evaluation);
  const stale = $derived(!page.current || page.evaluating);
  const blocker = $derived(startBlocker(evaluation, page.current && !page.evaluating, page.acknowledged, page.confirmation, page.starting || locked));
  const administrator = $derived(allows(session.role, 'administer'));
  const confirmation = $derived(evaluation?.confirmationNeeded ?? null);
  const replace = $derived(page.form.mode === 'replace');
  const keyImportOutcome = $derived(page.keyImportOf === null ? null : page.keyImportOf());
</script>

<section class={['box wide', { recalc: stale }]} aria-label={t('restore.start.title')} aria-busy={stale}>
  <h2>{t('restore.start.title')}<span>{page.evaluating ? t('restore.recalculating') : t('restore.start.aside')}</span></h2>
  {#if evaluation === null}
    <p class="msg">{page.evaluationError?.title ?? t('restore.start.loading')}</p>
  {:else if evaluation.checks.length === 0}
    <p class="msg calc">{evaluation.fieldErrors.length > 0 ? t('restore.start.fixFields') : (evaluation.problem?.message ?? t('restore.plan.none'))}</p>
  {:else}
    <dl class="checks calc">
      {#each evaluation.checks as check (check.code)}
        {const line = $derived(checkLine(check, kit))}
        {const tone = $derived(checkTone(check))}
        <dt>{t(`restore.check.${check.code}`)}</dt>
        <dd class={{ 'tx-bad': tone === 'bad', 'tx-warn': tone === 'warn', strong: tone !== null }}>
          <span class="stack">
            <span><RichText template={line.template} mono={line.mono} plain={line.plain} /></span>
            {#if check.detail != null && check.status === 'failure'}<span class="sub mono detail">{check.detail}</span>{/if}
            {#if check.reason?.fix != null && check.status === 'failure'}<span class="sub">{check.reason.fix}</span>{/if}
            {#if check.code === 'key' && check.variant === 'missing'}
              {#if administrator}
                <KeyImport keys={(check.keys ?? []).filter((key) => !key.available).map((key) => key.keyId)} disabled={locked} onimported={(outcomeOf) => { page.keyImportOf = outcomeOf; void page.reevaluate(); }} />
              {:else}
                <span class="sub">{t('restore.key.askAdministrator')}</span>
              {/if}
            {/if}
            {#if check.code === 'key'}<ActionResult outcome={keyImportOutcome} tasks={false} />{/if}
            {#if check.needsAcknowledgement}
              <label class="ack">
                <input type="checkbox" role="switch" class="sw" checked={page.acknowledged.includes(check.code)} disabled={locked} onchange={(event) => page.acknowledge(check.code, event.currentTarget.checked)} />
                <span>{t('restore.start.acknowledge')}</span>
              </label>
            {/if}
          </span>
        </dd>
      {/each}
    </dl>
  {/if}
  {#if confirmation !== null && replace}
    <div class="f sep confirm-replace">
      <label for="r-confirm">{t('restore.start.confirmLabel')}</label>
      <div class="stack">
        <input id="r-confirm" type="text" class="mono narrow" autocomplete="off" spellcheck="false" value={page.confirmation} disabled={locked} aria-describedby="r-confirm-hint" oninput={(event) => (page.confirmation = event.currentTarget.value)} />
        <span class="hint tx-warn strong" id="r-confirm-hint"><RichText template={t('restore.start.confirmHint')} mono={{ database: confirmation }} plain={{ server: evaluation?.targetServer ?? '' }} /></span>
      </div>
    </div>
  {/if}
  <div class="tb actions sep">
    <button type="button" class={['pri', { danger: replace }]} disabled={blocker !== null} onclick={() => void page.start()}>{page.starting ? t('restore.start.starting') : replace ? t('restore.start.buttonReplace') : t('restore.start.button')}</button>
    {#if !locked}
      <span class="sub" role="status">{blocker === null ? (replace ? t('restore.start.readyReplace') : t('restore.start.ready')) : blocker === 'busy' ? '' : t(`restore.start.blocker.${blocker}`)}</span>
    {/if}
  </div>
  {#if page.startError !== null}
    <p class="msg err" role="alert">{page.startError.title}{#if page.startError.code}<span class="code mono">{page.startError.code}</span>{/if}</p>
  {/if}
</section>
