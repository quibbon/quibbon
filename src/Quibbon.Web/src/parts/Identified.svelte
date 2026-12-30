<script lang="ts">
  // How many problems the rules identified alone, and for how many the AI was needed, for one server or for all of them.
  import { count } from '../lib/text.ts';
  import type { Card, Span } from '../lib/types.ts';
  let { servers }: { servers: Card[] } = $props();
  const spans: [Span, string][] = [['lastHour', 'Last hour'], ['today', 'Today'], ['week', '7 days'], ['month', '30 days'], ['total', 'Total']];
  const known = $derived(servers.filter(s => s.identified)), older = $derived(servers.length - known.length);
  const sum = (key: Span, who: 'rules' | 'ai') => known.reduce((n, s) => n + s.identified![key][who], 0);
  const first = $derived(known.map(s => s.identified!.since).sort()[0] ?? '');
</script>
{#if known.length > 0}
  <section class="card"><header><h2>Problems identified</h2></header>
    <div class="wide"><table class="numbers"><thead><tr><th scope="col"><span class="unseen">Identified by</span></th>{#each spans as [key, name] (key)}<th scope="col">{name}</th>{/each}</tr></thead>
      <tbody>{#each [['rules', 'By rules'], ['ai', 'By AI']] as const as [who, name] (who)}<tr><th scope="row">{name}</th>{#each spans as [key] (key)}<td>{sum(key, who).toLocaleString('en')}</td>{/each}</tr>{/each}</tbody></table></div>
    <div class="body"><p class="quiet">What the rules identify needs no AI and no tokens. Counted since {new Date(first).toLocaleDateString('en', { day: 'numeric', month: 'long', year: 'numeric' })}.{older > 0 ? ` ${count(older, 'server')} without numbers: not connected, or not updated yet.` : ''}</p></div>
  </section>
{/if}
