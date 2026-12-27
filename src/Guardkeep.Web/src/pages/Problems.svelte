<script lang="ts">
  import { act, ignore } from '../lib/act.ts';
  import { app, mayChange } from '../lib/app.svelte.ts';
  import { canIgnore, isLately, isOpen, waits } from '../lib/text.ts';
  import type { Card, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import List from '../parts/Problems.svelte';
  import Memory from '../parts/Memory.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const list = $derived(state.incidents.map(i => ({ ...i, of: card.name }))), open = $derived(list.filter(isOpen).sort((a, b) => Number(waits(b)) - Number(waits(a)))), closed = $derived(list.filter(i => !isOpen(i) && isLately(i, app.now)));
  const may = $derived(mayChange(card)), some = $derived(may ? open.filter(canIgnore) : []), canClear = $derived(may && closed.some(i => i.canIgnore));
</script>
<section class="card"><header><h2>Open</h2>{#if some.length > 1}<Act run={() => ignore(card.name, some)}>Ignore all</Act>{/if}</header>
  <div class="body">{#if open.length === 0}<p class="quiet">Nothing is open. When a rule finds a problem, it appears here.</p>{:else}<List list={open} canBeIgnored={some} />{/if}</div></section>
{#if closed.length > 0}<section class="card"><header><h2>Done in the last 7 days</h2>{#if canClear}<Act run={() => act(card.name, '/incidents/hide', JSON.stringify(list.filter(i => !isOpen(i)).map(i => i.id)))}>Clear the list</Act>{/if}</header><div class="body"><List list={closed} /></div></section>{/if}
{#if state.memory}<Memory {card} memory={state.memory} />{/if}
