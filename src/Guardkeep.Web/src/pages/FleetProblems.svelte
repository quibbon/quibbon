<script lang="ts">
  import { app, openProblems } from '../lib/app.svelte.ts';
  import { isOpen, waits } from '../lib/text.ts';
  import Problems from '../parts/Problems.svelte';
  const list = $derived(openProblems().sort((a, b) => Number(waits(b)) - Number(waits(a)) || Date.parse(b.openedAt ?? '') - Date.parse(a.openedAt ?? '')));
  const asked = $derived((app.state?.incidents ?? []).filter(i => !isOpen(i)).slice(0, 20).map(i => ({ ...i, of: 'fleet' })));
</script>
<div class="head"><div><h1>Problems</h1><p class="about">What is open on all servers. Each server keeps its own list of what is done.</p></div></div>
<section class="card"><header><h2>Open</h2></header><div class="body">{#if list.length === 0}<p class="quiet">Nothing is open. When a rule finds a problem, it appears here.</p>{:else}<Problems {list} isNamed />{/if}</div></section>
{#if asked.length > 0}<section class="card"><header><h2>Earlier questions about all servers</h2></header><div class="body"><Problems list={asked} /></div></section>{/if}
