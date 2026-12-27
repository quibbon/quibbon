<script lang="ts">
  // A small line without numbers, next to its number.
  let { values, top = 100, kind = 'cpu', width = 112, height = 30 }: { values: number[]; top?: number; kind?: string; width?: number; height?: number } = $props();
  const line = $derived(values.map((v, i) => `${i ? 'L' : 'M'}${(i / Math.max(1, values.length - 1) * width).toFixed(1)} ${(height - 1 - Math.min(v, top) / top * (height - 2)).toFixed(1)}`).join(''));
</script>
{#if values.length > 1}<svg class="wave {kind}" aria-hidden="true" {width} {height} viewBox="0 0 {width} {height}"><path class="fill" d="{line}L{width} {height}L0 {height}Z" /><path class="line" d={line} /></svg>{/if}
