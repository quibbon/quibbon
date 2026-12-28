<script lang="ts">
  // Something appeared on the server. A person says once whether it should be watched.
  import { act, changeWatched } from '../lib/act.ts';
  import { call, mayManage, on, refresh } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import type { Card, Found, State } from '../lib/types.ts';
  import { nameOf } from '../lib/watched.ts';
  import Act from './Act.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const things = $derived(state.watched?.new ?? []), may = $derived(mayManage(card));
  async function watch(key: string) {
    const kind = key.slice(0, key.indexOf(':')), name = nameOf(key);
    let change: object | null = kind === 'service' ? { services: [name] } : kind === 'kit' ? { kits: [name] } : kind === 'website' ? { websites: [{ name, url: `https://${name}/` }] } : null;
    if (!change) {
      // The folder and what is in it, as the server sees them now.
      const response = await call(on(card.name, '/look'), {}).catch(() => null), look: Found | null = response?.ok ? await response.json() : null;
      const found = look?.backups?.find(b => b.backup.name === name);
      if (found) change = { backups: [found.backup] };
    }
    const said = change ? await changeWatched(card.name, change) : { isOk: false, text: 'It is no longer there.' };
    tell(said.isOk ? said.text : `It is not watched. ${said.text}`, !said.isOk);
    await refresh();
  }
</script>
{#if things.length > 0}
  <section class="card"><header><h2>New on this server</h2></header><div class="body"><ul class="items">{#each things as t (t.key)}<li><span>{t.title}</span>
    {#if may}<div class="row"><Act kind="small primary" busy="Trying it…" run={() => watch(t.key)}>Watch it</Act><Act run={() => act(card.name, `/new/${encodeURIComponent(t.key)}/leave`, '')}>Not this one</Act></div>{/if}</li>{/each}</ul></div></section>
{/if}
