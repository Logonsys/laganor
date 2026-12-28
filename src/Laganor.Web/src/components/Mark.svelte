<script lang="ts">
  interface Props {
    href: string;
    large?: boolean;
  }

  let { href, large = false }: Props = $props();
</script>

<a class={['brand', { large }]} {href}><svg class="mark" viewBox="204 207 614 616" aria-hidden="true" focusable="false"><path class="mark-band" d="M512,208.63 A306.1,306.1 0 1 0 512,820.77 L672.11,820.77 A143.39,143.39 0 0 0 812.71,649.23 L512,649.23 A134.6,134.6 0 1 1 512,380.17 L512,208.63 Z" /><path class="mark-line" d="M512,286.14 A228.6,228.6 0 1 0 512,743.26 L799.47,743.26 A143.39,143.39 0 0 0 808.46,721.76 L512,721.76 A207.1,207.1 0 1 1 512,307.64 Z" /><path class="mark-core" d="M512,408.59 A106.2,106.2 0 1 0 512,620.81 L706.52,620.81 A106.2,106.2 0 0 1 811.5,711 A143.39,143.39 0 0 0 672.11,534 L544.1,534 A32.1,32.1 0 0 1 512,501.9 L512,408.59 Z" /><circle class="mark-dot" cx="544.1" cy="501.9" r="32.6" /></svg>Laganor</a>
