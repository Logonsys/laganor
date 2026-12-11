<script lang="ts">
  interface Props {
    template: string;
    values: Record<string, string>;
  }

  let { template, values }: Props = $props();

  const parts = $derived.by(() => {
    const result: { text: string; mono: boolean }[] = [];
    const pattern = /\{(\w+)\}/g;
    let last = 0;
    for (const match of template.matchAll(pattern)) {
      const name = match[1] ?? '';
      if ((match.index ?? 0) > last) {
        result.push({ text: template.slice(last, match.index), mono: false });
      }
      result.push(name in values ? { text: values[name] ?? '', mono: true } : { text: match[0], mono: false });
      last = (match.index ?? 0) + match[0].length;
    }
    if (last < template.length) {
      result.push({ text: template.slice(last), mono: false });
    }
    return result;
  });
</script>

{#each parts as part, index (index)}{#if part.mono}<span class="mono">{part.text}</span>{:else}{part.text}{/if}{/each}
