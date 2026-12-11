<script lang="ts">
  interface Props {
    template: string;
    mono?: Record<string, string>;
    plain?: Record<string, string>;
  }

  let { template, mono = {}, plain = {} }: Props = $props();

  const parts = $derived.by(() => {
    const result: { text: string; mono: boolean }[] = [];
    const pattern = /\{(\w+)\}/g;
    let last = 0;
    for (const match of template.matchAll(pattern)) {
      const name = match[1] ?? '';
      const index = match.index ?? 0;
      if (index > last) {
        result.push({ text: template.slice(last, index), mono: false });
      }
      if (name in mono) {
        result.push({ text: mono[name] ?? '', mono: true });
      } else if (name in plain) {
        result.push({ text: plain[name] ?? '', mono: false });
      } else {
        result.push({ text: match[0], mono: false });
      }
      last = index + match[0].length;
    }
    if (last < template.length) {
      result.push({ text: template.slice(last), mono: false });
    }
    return result;
  });
</script>

{#each parts as part, index (index)}{#if part.mono}<span class="mono">{part.text}</span>{:else}{part.text}{/if}{/each}
