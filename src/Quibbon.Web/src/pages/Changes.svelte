<script lang="ts">
  // What changed on the server, with the problems between, so that one can see what came before what.
  import { app, linkTo } from '../lib/app.svelte.ts';
  import { iconOf, kinds } from '../lib/changes.ts';
  import { filterOf } from '../lib/filter.svelte.ts';
  import { factsOf, factsOfChange, fits, hasWords, typesOf, withPast, type Facts } from '../lib/filter.ts';
  import { clock, time } from '../lib/text.ts';
  import type { Card, Change, Problem, State } from '../lib/types.ts';
  import Finder from '../parts/Finder.svelte';
  import Icon from '../parts/Icon.svelte';
  let { card, state: now }: { card: Card; state: State } = $props();
  let shown = $state(100);
  const filter = $derived(filterOf(`${card.name}/changes`));
  interface Row { at: string; facts: Facts; change?: Change; problem?: Problem }
  const all = $derived.by((): Row[] => {
    const list = app.timeline ?? [], oldest = Date.parse(list.at(-1)?.at ?? '');
    const problems = withPast(now.incidents, app.past).filter(i => i.isProblem && i.openedAt && !(Date.parse(i.openedAt) < oldest)).map(i => ({ at: i.openedAt!, problem: i, facts: { ...factsOf(i, app.now), until: Date.parse(i.openedAt!), type: 'problem' } }));
    return [...list.map(c => ({ at: c.lastAt, change: c, facts: factsOfChange(c) })), ...problems].sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
  });
  const list = $derived(all.filter(r => fits(r.facts, filter, app.now)));
  const days = $derived([...Map.groupBy(list.slice(0, shown), r => new Date(r.at).toLocaleDateString([], { weekday: 'long', month: 'long', day: 'numeric' }))]);
</script>
{#if all.length > 0 || filter.isOn}<Finder {filter} types={typesOf({ ...kinds, problem: 'Problem' }, all.map(r => r.facts), filter.type)} found={list.length} of={all.length} />{/if}
<section class="card timeline"><header><h2>What changed</h2></header><div class="body">
  {#if !app.timeline}<p class="quiet">The server did not answer. Its helper may be away.</p>{:else}
    <p class="quiet">Updates, restarts, replaced containers and edited settings of the last 30 days. The AI gets the latest of them when it looks at a problem.</p>
    {#if all.length === 0}<p>No change was noticed yet.</p>{:else if list.length === 0}<p>Nothing fits the filters.</p>{/if}
    {#each days as [day, rows] (day)}<div><h3>{day}</h3><ul>
      {#each rows as r, i (i)}<li><time class="quiet" datetime={r.at}>{clock(r.at)}</time>
        {#if r.problem}<Icon name="alert" kind="bad" /><div><a href={linkTo(card.name, r.problem.id)}>{r.problem.title}</a> <span class="bad">Problem</span></div>
        {:else if r.change}{@const c = r.change}{@const rest = c.total - c.items.length}<Icon name={iconOf(c.kind)} /><div><span class="unseen">{kinds[c.kind] ?? c.kind}: </span>{c.title}{#if c.kind === 'action' && c.items.length === 1}<span class="quiet">, {c.items[0]}</span>{/if}{#if c.times > 1}{' '}<span class="quiet">{c.times} times since {time(c.at)}</span>{/if}
          {#if c.items.length > 1}<details open={filter.text.trim() !== '' && !hasWords(c.title, filter.text)}><summary class="quiet">Show them</summary><ul>{#each c.items as item, j (j)}<li>{item}</li>{/each}{#if rest > 0}<li class="quiet">and {rest} more</li>{/if}</ul></details>{/if}</div>{/if}</li>{/each}</ul></div>{/each}
    {#if list.length > shown}<div class="row"><button type="button" onclick={() => { shown += 200; }}>Show older ones</button></div>{/if}
  {/if}</div></section>
