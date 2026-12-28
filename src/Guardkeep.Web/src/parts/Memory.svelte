<script lang="ts">
  import { act } from '../lib/act.ts';
  import { app, call, mayChange, mayManage, message, noAnswer, on, product } from '../lib/app.svelte.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { count, since, time } from '../lib/text.ts';
  import type { Card, Memory } from '../lib/types.ts';
  import ManageMemory from '../dialogs/ManageMemory.svelte';
  import AddNote from '../dialogs/AddNote.svelte';
  import Act from './Act.svelte';
  let { card, memory: all }: { card: Card; memory: Memory } = $props();
  let text = $state(''), found = $state.raw<Memory | null>(null);
  // An older server sends no total, and cannot search.
  const canSearch = $derived(all.total !== undefined), may = $derived(mayManage(card)), memory = $derived(found ?? all);
  async function search() {
    const words = text.trim();
    if (words === '') { found = null; return; }
    const response = await call(on(card.name, '/memory/search'), { text: JSON.stringify({ text: words }) }).catch(() => null);
    if (text.trim() !== words) return;
    found = response?.ok ? await response.json() : null;
    if (!response?.ok) tell(response ? await message(response) : noAnswer, true);
  }
  async function forget(id: string, title: string, question: string) {
    if (!await ask(title, question, 'Forget', true)) return;
    if (await act(card.name, `/memory/${encodeURIComponent(id)}/forget`) && found) await search();
  }
  const clear = () => { text = ''; found = null; };
</script>
<section class="card"><header><h2>What {product} remembers</h2>{#if mayChange(card)}<div class="row"><button type="button" class="small" onclick={() => open(AddNote, { server: card.name })}>Add a note</button>{#if canSearch && may}<button type="button" class="small" onclick={() => open(ManageMemory, { card, done: clear })}>Manage</button>{/if}</div>{/if}</header>
  <div class="body">
    <p class="quiet">{all.isForAi === false ? `The AI does not use this. ${product} still remembers what helped, and offers it when no AI can be reached.` : 'The AI gets the few notes that fit a problem best, and what helped before. It can search for the rest. Your notes tell it what is normal here.'}</p>
    {#if all.isForAi !== undefined}<label class="choice"><input type="checkbox" role="switch" checked={all.isForAi} disabled={!may} onclick={e => { e.preventDefault(); act(card.name, '/memory/ai', all.isForAi ? 'off' : 'on'); }}><span>The AI uses the memory</span></label>{/if}
    {#if canSearch && all.notes.length + all.lessons.length > 0}<input type="search" maxlength="200" aria-label="Search the memory" placeholder="Search, then press Enter" bind:value={text} oninput={() => { if (text === '') found = null; }} onkeydown={e => { if (e.key === 'Enter') search(); }}>{/if}
    {#if found}<p role="status">Found {count(memory.notes.length, 'note')} and {count(memory.total ?? 0, 'problem')}.</p>{/if}
    {#if memory.notes.length > 0}<ul class="items">{#each memory.notes as n (n.id)}<li><div><p class="break">{n.text}</p><p class="quiet">{[n.title ? `about "${n.title}"` : null, n.by, time(n.at)].filter(Boolean).join(' · ')}</p></div>{#if may}<Act run={() => forget(n.id, 'Delete this note?', n.text)}>Forget</Act>{/if}</li>{/each}</ul>{/if}
    {#if memory.lessons.length === 0}{#if !found}<p class="quiet">When a problem ends, what helped appears here.</p>{/if}{:else}
      <ul class="items">{#each memory.lessons as l (l.key)}<li><div><b>{l.title}</b> <span class="quiet">· {count(l.times, 'time')}, last {since(l.lastAt, app.now)}</span>
        {#each l.fixes.filter(f => f.helped > 0) as f, i (i)}<p class="quiet"><span class="good">Helped</span> {f.helped} of {count(f.helped + f.failed, 'time')}: {f.preview}</p>{/each}
        {#each l.fixes.filter(f => f.helped === 0) as f, i (i)}<p class="quiet"><span class="warn">Did not help</span>: {f.preview}</p>{/each}
        {#if l.unaided > 0}<p class="quiet">Ended {count(l.unaided, 'time')} without {product}</p>{/if}</div>
        {#if may}<Act run={() => forget(l.key, 'Forget what helped?', l.title)}>Forget</Act>{/if}</li>{/each}</ul>{/if}
  </div></section>
