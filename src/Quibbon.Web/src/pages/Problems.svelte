<script lang="ts">
  import { act, ignore } from '../lib/act.ts';
  import { app, mayChange } from '../lib/app.svelte.ts';
  import { filterOf } from '../lib/filter.svelte.ts';
  import { factsOf, fits, topics, typesOf, withPast } from '../lib/filter.ts';
  import { canIgnore, isLately, isOpen, waits } from '../lib/text.ts';
  import type { Card, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Finder from '../parts/Finder.svelte';
  import List from '../parts/Problems.svelte';
  import Memory from '../parts/Memory.svelte';
  let { card, state: now }: { card: Card; state: State } = $props();
  const filter = $derived(filterOf(`${card.name}/problems`));
  let isLong = $state(false);
  const all = $derived(withPast(now.incidents, app.past).map(i => ({ ...i, of: card.name, facts: factsOf(i, app.now) }))), list = $derived(all.filter(i => fits(i.facts, filter, app.now)));
  const open = $derived(list.filter(isOpen).sort((a, b) => Number(waits(b)) - Number(waits(a)))), done = $derived(list.filter(i => !isOpen(i)));
  // Who looks for something wants to find it, however old it is.
  const closed = $derived(filter.isOn || isLong ? done : done.filter(i => isLately(i, app.now)));
  const may = $derived(mayChange(card)), some = $derived(may ? open.filter(canIgnore) : []), canClear = $derived(may && closed.some(i => i.canIgnore));
</script>
{#if all.length > 0 || filter.isOn}<Finder {filter} types={typesOf(topics, all.map(i => i.facts), filter.type)} found={list.length} of={all.length} />{/if}
<section class="card"><header><h2>Open</h2>{#if some.length > 1}<Act run={() => ignore(card.name, some)}>{filter.isOn ? `Ignore these ${some.length}` : 'Ignore all'}</Act>{/if}</header>
  <div class="body">{#if open.length > 0}<List list={open} canBeIgnored={some} />{:else if filter.isOn}<p class="quiet">Nothing that is open fits the filters.</p>{:else}<p class="quiet">Nothing is open. When a rule finds a problem, it appears here.</p>{/if}</div></section>
{#if done.length > 0}<section class="card"><header><h2>{filter.isOn || isLong ? 'Done' : 'Done in the last 7 days'}</h2>{#if canClear}<Act run={() => act(card.name, '/incidents/hide', JSON.stringify(closed.map(i => i.id)))}>{filter.isOn ? closed.length === 1 ? 'Clear this one' : `Clear these ${closed.length}` : 'Clear the list'}</Act>{/if}</header>
  <div class="body">{#if closed.length > 0}<List list={closed} />{/if}{#if closed.length < done.length}<div class="row"><button type="button" onclick={() => { isLong = true; }}>Show older ones</button></div>{/if}</div></section>{/if}
{#if now.memory}<Memory {card} memory={now.memory} />{/if}
