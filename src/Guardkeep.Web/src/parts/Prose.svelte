<script lang="ts">
  import { blocks, pieces } from '../lib/prose.ts';
  let { text }: { text: string } = $props();
</script>
{#snippet line(text: string)}{#each pieces(text) as p, i (i)}{#if p.kind === 'code'}<code>{p.text}</code>{:else if p.kind === 'bold'}<b>{p.text}</b>{:else}{p.text}{/if}{/each}{/snippet}
<div class="prose">{#each blocks(text) as b, i (i)}{#if b.kind === 'code'}<pre>{b.lines[0]}</pre>{:else if b.kind === 'ol'}<ol start={b.start}>{#each b.lines as l, j (j)}<li>{@render line(l)}</li>{/each}</ol>{:else if b.kind === 'ul'}<ul>{#each b.lines as l, j (j)}<li>{@render line(l)}</li>{/each}</ul>{:else}<p>{@render line(b.lines[0] ?? '')}</p>{/if}{/each}</div>
