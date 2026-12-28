<script lang="ts">
  import { app, link } from '../lib/app.svelte.ts';
  import { changes } from '../lib/lately.svelte.ts';
  import { labelOf, since } from '../lib/text.ts';
  import { iconOf } from '../lib/changes.ts';
  import Icon from './Icon.svelte';
  $effect(() => changes.ask(app.fleet.servers));
  const list = $derived(app.fleet.servers.flatMap(s => (changes.of[s.name] ?? []).map(c => ({ ...c, of: s.name, server: labelOf(s) }))).sort((a, b) => Date.parse(b.lastAt) - Date.parse(a.lastAt)).slice(0, 6));
</script>
{#if list.length > 0}
  <section class="card"><header><h2>Latest changes</h2></header>
    <div class="body"><ul class="items">{#each list as c, i (i)}<li><a class="problem" href={link(c.of, 'changes')}><Icon name={iconOf(c.kind)} kind="quiet" /><span><span class="clamp">{c.title}</span><span class="quiet">{c.server}, {since(c.lastAt, app.now)}</span></span></a></li>{/each}</ul></div>
  </section>
{/if}
