<script lang="ts" generics="T extends string">
  import { onMount, tick } from 'svelte';
  import { segmentedFits } from '../lib/segmented';

  interface Option {
    value: T;
    label: string;
    lang?: string;
    disabled?: boolean;
  }

  interface Props {
    name: string;
    label: string;
    options: Option[];
    value: T;
    compact?: boolean;
    fill?: boolean;
    disabled?: boolean;
    describedby?: string;
    onchange: (value: T) => void;
  }

  let { name, label, options, value, compact = false, fill = false, disabled = false, describedby, onchange }: Props = $props();

  let element = $state<HTMLDivElement | null>(null);
  let stacked = $state(false);
  let labelColumn = 0;
  const unstackMargin = 8;

  function measure(): void {
    const node = element;
    const grid = node?.closest('.f');
    if (node === null || !(grid instanceof HTMLElement)) {
      stacked = false;
      return;
    }
    node.classList.add('measuring');
    const widths = [...node.querySelectorAll('span')].map((span) => span.getBoundingClientRect().width);
    node.classList.remove('measuring');
    const style = getComputedStyle(grid);
    const tracks = style.gridTemplateColumns.split(' ').map((track) => Number.parseFloat(track)).filter((track) => Number.isFinite(track));
    const inner = grid.clientWidth - Number.parseFloat(style.paddingLeft) - Number.parseFloat(style.paddingRight);
    const gap = Number.parseFloat(style.columnGap);
    if (!stacked || labelColumn === 0) {
      labelColumn = tracks[0] ?? 0;
    }
    const available = tracks.length > 1 ? inner - labelColumn - (Number.isFinite(gap) ? gap : 0) : inner;
    stacked = !segmentedFits(widths, stacked ? available - unstackMargin : available, fill);
  }

  $effect(() => {
    void options.map((option) => option.label).join('|');
    void tick().then(measure);
  });

  onMount(() => {
    const grid = element?.closest('.f');
    if (!(grid instanceof HTMLElement) || typeof ResizeObserver === 'undefined') {
      return;
    }
    const observer = new ResizeObserver(() => measure());
    observer.observe(grid);
    void document.fonts?.ready.then(measure);
    return () => observer.disconnect();
  });
</script>

<div class="seg" class:compact class:fill class:stacked bind:this={element} role="radiogroup" aria-label={label} aria-describedby={describedby}>
  {#each options as option (option.value)}
    <label class:off={disabled || option.disabled === true}>
      <input type="radio" {name} value={option.value} checked={option.value === value} disabled={disabled || option.disabled === true} onchange={() => onchange(option.value)} />
      <span lang={option.lang}>{option.label}</span>
    </label>
  {/each}
</div>
