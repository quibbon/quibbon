<script lang="ts">
  import { app, nameOf, openProblems } from '../lib/app.svelte.ts';
  import { filterOf } from '../lib/filter.svelte.ts';
  import { factsOf, fits, topics, typesOf } from '../lib/filter.ts';
  import { isOpen, waits } from '../lib/text.ts';
  import type { PlacedProblem } from '../lib/types.ts';
  import Finder from '../parts/Finder.svelte';
  import Problems from '../parts/Problems.svelte';
  const filter = filterOf('fleet/problems');
  const open = $derived(openProblems().sort((a, b) => Number(waits(b)) - Number(waits(a)) || Date.parse(b.openedAt ?? '') - Date.parse(a.openedAt ?? '')));
  const asked = $derived((app.state?.incidents ?? []).filter(i => !isOpen(i)).slice(0, 20).map(i => ({ ...i, of: 'fleet' })));
  const isShown = (i: PlacedProblem) => fits(factsOf(i, app.now, nameOf(i.of)), filter, app.now), list = $derived(open.filter(isShown)), questions = $derived(asked.filter(isShown)), all = $derived([...open, ...asked]);
</script>
<div class="head"><div><h1>Problems</h1><p class="about">What is open on all servers. Each server keeps its own list of what is done.</p></div></div>
{#if all.length > 0 || filter.isOn}<Finder {filter} types={typesOf(topics, all.map(i => factsOf(i, app.now)), filter.type)} found={list.length + questions.length} of={all.length} />{/if}
<section class="card"><header><h2>Open</h2></header><div class="body">{#if list.length === 0 && open.length > 0}<p class="quiet">Nothing that is open fits the filters.</p>{:else if list.length === 0}<p class="quiet">Nothing is open. When a rule finds a problem, it appears here.</p>{:else}<Problems {list} isNamed />{/if}</div></section>
{#if questions.length > 0}<section class="card"><header><h2>Earlier questions about all servers</h2></header><div class="body"><Problems list={questions} /></div></section>{/if}
