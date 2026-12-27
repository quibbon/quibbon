<script lang="ts">
  // What the AI used, for one server or for all of them.
  import { about, count, labelOf } from '../lib/text.ts';
  import type { Card, Span, Use } from '../lib/types.ts';
  let { servers }: { servers: Card[] } = $props();
  const spans: [Span, string][] = [['lastHour', 'Last hour'], ['today', 'Today'], ['week', '7 days'], ['month', '30 days'], ['total', 'Total']];
  const rows = $derived(servers.filter(s => s.tokens)), older = $derived(servers.length - rows.length);
  const sum = (key: Span) => rows.reduce((t, s) => ({ input: t.input + s.tokens![key].input, output: t.output + s.tokens![key].output }), { input: 0, output: 0 });
  const lines = $derived([...rows.map(s => ({ name: labelOf(s), of: (key: Span): Pick<Use, 'input' | 'output'> => s.tokens![key], isSum: false })), ...(rows.length > 1 ? [{ name: 'All servers', of: sum, isSum: true }] : [])]);
  const first = $derived(rows.map(s => s.tokens!.since).sort()[0] ?? '');
</script>
{#if rows.length > 0}
  <section class="card"><header><h2>Tokens used by the AI</h2></header>
    <div class="wide"><table class="numbers"><thead><tr><th scope="col"><span class="unseen">Server</span></th>{#each spans as [key, name] (key)}<th scope="col">{name}</th>{/each}</tr></thead>
      <tbody>{#each lines as l, i (i)}<tr class={l.isSum ? 'sum' : ''}><th scope="row">{l.name}</th>{#each spans as [key] (key)}{@const t = l.of(key)}<td title="{about(t.input)} read, {about(t.output)} written">{about(t.input + t.output)}</td>{/each}</tr>{/each}</tbody></table></div>
    <div class="body"><p class="quiet">Read and written together. Of the total, {about(sum('total').input)} were read and {about(sum('total').output)} written since {new Date(first).toLocaleDateString('en', { day: 'numeric', month: 'long', year: 'numeric' })}.{rows.some(s => s.tokens!.total.isEstimated) ? ' Some are estimates, because a model did not say.' : ''}{servers.length > 1 ? ' What a server asks the AI of the hub counts for that server.' : ''}{older > 0 ? ` ${count(older, 'server')} without numbers: not connected, or not updated yet.` : ''}</p></div>
  </section>
{/if}
