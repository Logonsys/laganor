<script lang="ts">
  import { encode, svgPath, type ErrorCorrection } from '../lib/qr';

  interface Props {
    value: string;
    label: string;
    level?: ErrorCorrection;
    maxVersion?: number;
    scale?: number;
  }

  let { value, label, level = 'M', maxVersion = 40, scale = 4 }: Props = $props();

  const symbol = $derived(encode(value, level, { maxVersion }));
  const extent = $derived(symbol === null ? 0 : symbol.size + 8);
</script>

{#if symbol !== null}
  <svg class="qr" role="img" aria-label={label} viewBox="0 0 {extent} {extent}" width={extent * scale} height={extent * scale} shape-rendering="crispEdges">
    <rect class="qr-bg" x="0" y="0" width={extent} height={extent} />
    <path class="qr-fg" d={svgPath(symbol)} />
  </svg>
{/if}
