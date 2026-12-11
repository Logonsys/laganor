<script lang="ts">
  import { formatUtc } from '../lib/format';
  import { t } from '../lib/i18n.svelte';
  import { byteCapacity } from '../lib/qr';
  import { compactDocument, sheetRows } from '../lib/setup';
  import QrCode from './QrCode.svelte';

  interface Props {
    document: string;
    keyId: string;
    createdUtc: string | null;
    hostName: string;
    product: string;
    printedUtc: Date;
  }

  let { document, keyId, createdUtc, hostName, product, printedUtc }: Props = $props();

  const qrMaxVersion = 25;
  const compact = $derived(compactDocument(document));
  const rows = $derived(sheetRows(compact));
  const fitsQr = $derived(new TextEncoder().encode(compact).length <= byteCapacity(qrMaxVersion, 'M'));
</script>

<section class="print-sheet" aria-hidden="true">
  <h1>{t('sheet.title')}</h1>
  <dl>
    <dt>{t('sheet.product')}</dt>
    <dd>{product}</dd>
    <dt>{t('sheet.host')}</dt>
    <dd class="mono">{hostName}</dd>
    <dt>{t('sheet.keyId')}</dt>
    <dd class="mono">{keyId}</dd>
    <dt>{t('sheet.created')}</dt>
    <dd class="mono">{formatUtc(createdUtc)}</dd>
    <dt>{t('sheet.printed')}</dt>
    <dd class="mono">{formatUtc(printedUtc)}</dd>
  </dl>
  <h2>{t('sheet.document')}</h2>
  <table class="sheet-rows">
    <thead><tr><th class="n">{t('sheet.row')}</th><th>{t('sheet.text')}</th><th class="n">{t('sheet.checksum')}</th></tr></thead>
    <tbody>
      {#each rows as row (row.number)}
        <tr><td class="n">{String(row.number).padStart(2, '0')}</td><td class="mono">{row.groups.join(' ')}</td><td class="n">{row.checksum}</td></tr>
      {/each}
    </tbody>
  </table>
  {#if fitsQr}
    <div class="sheet-qr">
      <QrCode value={compact} label={t('sheet.qr')} level="M" maxVersion={qrMaxVersion} scale={2} />
      <span>{t('sheet.qr')}</span>
    </div>
  {/if}
  <h2>{t('sheet.restore')}</h2>
  <ol>
    <li>{t('sheet.restore1')}</li>
    <li>{t('sheet.restore2')}</li>
    <li>{t('sheet.restore3')}</li>
  </ol>
  <dl class="blanks">
    <dt>{t('sheet.fileKept')}</dt>
    <dd></dd>
    <dt>{t('sheet.passphraseKept')}</dt>
    <dd></dd>
  </dl>
</section>
