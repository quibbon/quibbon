<script lang="ts">
  // What changed on the server, with the problems between, so that one can see what came before what.
  import { app, linkTo } from '../lib/app.svelte.ts';
  import { iconOf, kinds } from '../lib/changes.ts';
  import { clock, time } from '../lib/text.ts';
  import type { Card, Change, Problem, State } from '../lib/types.ts';
  import Icon from '../parts/Icon.svelte';
  let { card, state: now }: { card: Card; state: State } = $props();
  let shown = $state(100);
  interface Row { at: string; change?: Change; problem?: Problem }
  const all = $derived.by((): Row[] => {
    const list = app.timeline ?? [], oldest = Date.parse(list.at(-1)?.at ?? '');
    const problems = now.incidents.filter(i => i.isProblem && i.openedAt && !(Date.parse(i.openedAt) < oldest)).map(i => ({ at: i.openedAt!, problem: i }));
    return [...list.map(c => ({ at: c.lastAt, change: c })), ...problems].sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
  });
  const days = $derived([...Map.groupBy(all.slice(0, shown), r => new Date(r.at).toLocaleDateString([], { weekday: 'long', month: 'long', day: 'numeric' }))]);
</script>
<section class="card timeline"><header><h2>What changed</h2></header><div class="body">
  {#if !app.timeline}<p class="quiet">The server did not answer. Its helper may be away.</p>{:else}
    <p class="quiet">Updates, restarts, replaced containers and edited settings of the last 30 days. The AI gets the latest of them when it looks at a problem.</p>
    {#if all.length === 0}<p>No change was noticed yet.</p>{/if}
    {#each days as [day, rows] (day)}<div><h3>{day}</h3><ul>
      {#each rows as r, i (i)}<li><time class="quiet" datetime={r.at}>{clock(r.at)}</time>
        {#if r.problem}<Icon name="alert" kind="bad" /><div><a href={linkTo(card.name, r.problem.id)}>{r.problem.title}</a> <span class="bad">Problem</span></div>
        {:else if r.change}{@const c = r.change}{@const rest = c.total - c.items.length}<Icon name={iconOf(c.kind)} /><div><span class="unseen">{kinds[c.kind] ?? c.kind}: </span>{c.title}{#if c.kind === 'action' && c.items.length === 1}<span class="quiet">, {c.items[0]}</span>{/if}{#if c.times > 1}{' '}<span class="quiet">{c.times} times since {time(c.at)}</span>{/if}
          {#if c.items.length > 1}<details><summary class="quiet">Show them</summary><ul>{#each c.items as item, j (j)}<li>{item}</li>{/each}{#if rest > 0}<li class="quiet">and {rest} more</li>{/if}</ul></details>{/if}</div>{/if}</li>{/each}</ul></div>{/each}
    {#if all.length > shown}<div class="row"><button type="button" onclick={() => { shown += 200; }}>Show older ones</button></div>{/if}
  {/if}</div></section>
