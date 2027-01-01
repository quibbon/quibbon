<script module lang="ts">
  import type { Found } from '../lib/types.ts';
  // What a look around found, and the ticks that are not saved. Both stay while the person looks at another page.
  let kept: { server: string; picks: Record<string, boolean>; look?: Found } = { server: '', picks: {} };
</script>
<script lang="ts">
  import { onDestroy } from 'svelte';
  import { act, changeWatched } from '../lib/act.ts';
  import { app, call, isPhone, mayChange, mayManage, message, noAnswer, on, product, refresh, signs } from '../lib/app.svelte.ts';
  import { open } from '../lib/talk.svelte.ts';
  import { count } from '../lib/text.ts';
  import type { Card, State } from '../lib/types.ts';
  import { changedLines, changeOf, isPicked, nameOf, titleOf, typeOf, watchList, type Line, type Picks } from '../lib/watched.ts';
  import Act from '../parts/Act.svelte';
  import Attacks from '../parts/Attacks.svelte';
  import Chip from '../parts/Chip.svelte';
  import Icon, { type IconName } from '../parts/Icon.svelte';
  import Jobs from '../parts/Jobs.svelte';
  import Menu, { type Item } from '../parts/Menu.svelte';
  import NewThings from '../parts/NewThings.svelte';
  import AddWatch from '../dialogs/AddWatch.svelte';
  import EditDisk from '../dialogs/EditDisk.svelte';
  let { card, state: now }: { card: Card; state: State } = $props();

  // svelte-ignore state_referenced_locally
  const before = kept.server === card.name ? kept : { picks: {}, look: undefined };
  let picks = $state<Picks>({ ...before.picks }), look = $state.raw<Found | undefined>(before.look), isLooking = $state(false), withRemoved = $state(false), withOthers = $state(false), filter = $state('all');
  let told = $state<{ text: string; isBad: boolean } | null>(null);
  // svelte-ignore state_referenced_locally
  const name = card.name;
  onDestroy(() => { kept = { server: name, picks: $state.snapshot(picks), look }; });

  const w = $derived(now.watched), may = $derived(mayManage(card) && !!w?.mayChange);
  const list = $derived(w ? watchList(now, look, withRemoved, withOthers) : []), changed = $derived(changedLines(list, picks)), found = $derived(list.filter(e => e.isFound && !e.isOther)), others = $derived(look?.others?.length ?? 0);
  const types: Record<string, [IconName, string]> = { service: ['gear', 'Service'], container: ['box', 'Container'], website: ['globe', 'Website'], certificate: ['certificate', 'Certificate'], kit: ['data', 'Application'], disk: ['disk', 'Disk'], backup: ['file', 'Backup'] };
  const filters: Record<string, [string, (e: Line) => boolean]> = {
    all: ['All', () => true], services: ['Services', e => ['service', 'container'].includes(typeOf(e.key))], websites: ['Websites', e => ['website', 'certificate'].includes(typeOf(e.key))],
    data: ['Disks and data', e => ['disk', 'kit', 'backup'].includes(typeOf(e.key))], off: ['Not watched', e => !e.isOn],
  };
  const shown = $derived(list.filter(filters[filter]![1]));
  const note = (e: Line) => [e.url && e.url !== `https://${nameOf(e.key)}/` ? e.url : null, e.note, e.isFixed ? 'in the settings file' : null, e.isAdded ? e.disk ? 'changed here' : 'added here' : null].filter(Boolean).join(' · ');

  async function lookAround() {
    isLooking = true;
    told = null;
    const response = await call(on(name, '/look'), {}).catch(() => null);
    if (response?.ok) {
      look = await response.json();
      // Right after a server was added, what works is ticked, and the person takes away what is not wanted.
      if (app.fresh === name) for (const e of watchList(now, look, false)) if (e.isFound && e.works) picks[e.key] ??= true;
    } else told = { isBad: true, text: response ? await message(response) : noAnswer };
    if (app.fresh === name) app.fresh = '';
    isLooking = false;
  }
  $effect(() => { if (may && app.fresh === name && !isLooking) lookAround(); });

  async function change(what: object, done?: string) {
    const said = await changeWatched(name, what);
    told = said.isOk ? { isBad: false, text: done ?? said.text } : { isBad: true, text: `Nothing was changed. ${said.text}` };
    if (said.isOk) await refresh();
    return said.isOk;
  }
  async function save() { if (await change(changeOf(now, list, picks))) picks = {}; }
  async function hide(e: Line) { if (await change({ hide: [e.key] }, `${titleOf(e)} was removed from the list.`)) delete picks[e.key]; }
  function items(e: Line): Item[] {
    const isOn = isPicked(picks, e);
    return [
      ...(e.disk && may ? [{ text: 'Limit', run: () => open(EditDisk, { server: name, disk: e.disk! }) }] : []),
      ...(e.test && mayChange(card) ? [{ text: 'Test the restore now', run: () => act(name, `/backups/${encodeURIComponent(e.backupName!)}/test`) }] : []),
      ...(may && !e.isFixed ? [{ text: isOn ? 'Do not watch it' : 'Watch it', run: () => { picks[e.key] = !isOn; } }] : []),
      ...(may && e.canHide ? [{ text: 'Remove from the list', run: () => hide(e), isDangerous: true }] : []),
    ];
  }
</script>
{#if !w}<p class="quiet">Update this server to choose here what is watched.</p>{:else}
  <NewThings {card} state={now} />
  <section class="card" aria-labelledby="watched-title"><header><h2 id="watched-title">What is watched here</h2>{#if may}<div class="row"><button type="button" class="small" disabled={isLooking} onclick={lookAround}><Icon name="search" size={14} />{isLooking ? 'Looking…' : 'Look for more'}</button><button type="button" class="small" onclick={() => open(AddWatch, { server: name, watched: w })}><Icon name="plus" size={14} />Add by name</button></div>{/if}</header>
    <div class="body">
      <p class="quiet">{!w.mayChange ? 'The settings file of this server says that this can only be changed there.' : isPhone ? 'You can change this on a computer.' : !may && signs(name) ? 'Only an owner of this server can change this.' : !app.isAdmin && !signs(name) ? 'Only an administrator can change this.' : !may ? 'Only a hub that may manage this server can change this here.' : `Tick what ${product} should watch, then save. Everything is tried first. If something you added here stops, ${product} may offer to restart it, but always asks you.`}</p>
      {#if look && !isLooking && !told}<p role="status">{found.length > 0 ? `Found ${count(found.length, 'thing')} that ${found.length === 1 ? 'is' : 'are'} not watched yet.` : 'Everything that was found is in the list already.'}</p>{/if}
      {#if others > 0 && !isLooking}<p class="quiet row">{count(others, 'other service')} {others === 1 ? 'runs' : 'run'} here too. <button type="button" class="small" onclick={() => { withOthers = !withOthers; }}>{withOthers ? 'Hide' : 'Show'}</button></p>{/if}
      {#each look?.notes ?? [] as n, i (i)}<p class="warn">{n}</p>{/each}
      {#if told}<p class={told.isBad ? 'bad' : 'good'} role="status">{told.text}</p>{/if}
      <div class="filters" role="group" aria-label="Show">{#each Object.entries(filters) as [id, [text, is]] (id)}{@const n = list.filter(is).length}{#if id === 'all' || n > 0}<button type="button" aria-pressed={filter === id} onclick={() => { filter = id; }}>{text} {n}</button>{/if}{/each}</div>
    </div>
    {#if shown.length === 0}<div class="body"><p class="quiet">Nothing yet.{may ? ' "Look for more" finds services, containers, websites, databases and backups.' : ''}</p></div>{:else}
      <ul class="watch">{#each shown as e (e.key)}{@const [icon, type] = types[typeOf(e.key)] ?? ['dot', '']}{@const more = items(e)}
        <li class={changed.includes(e) ? 'changed' : ''}><label class="choice"><input type="checkbox" checked={isPicked(picks, e)} disabled={!may || e.isFixed} onchange={ev => { picks[e.key] = ev.currentTarget.checked; }}><span class="type" title={type}><Icon name={icon} /></span>
            <span><b>{titleOf(e)}</b><span class="quiet"><span class="unseen">{type}. </span>{note(e)}</span></span></label>
          <div class="is">{#if e.status[1].length > 34}<span class={e.status[0]}>{e.status[1]}</span>{:else}<Chip kind={e.status[0]} text={e.status[1].charAt(0).toUpperCase() + e.status[1].slice(1)} />{/if}{#if e.test}<span class={e.test[0]}>Restore test: {e.test[1]}</span>{/if}</div>
          <div class="tools">{#if more.length > 0}<Menu label="More for {titleOf(e)}" items={more} />{/if}</div></li>{/each}</ul>{/if}
    {#if (w.hidden?.length ?? 0) > 0}<div class="body"><p class="quiet row">{count(w.hidden!.length, 'entry', 'entries')} removed from the list. <button type="button" class="small" onclick={() => { withRemoved = !withRemoved; }}>{withRemoved ? 'Hide' : 'Show'}</button></p></div>{/if}
    {#if changed.length > 0}<div class="save"><span class="grow">{count(changed.length, 'change')} not saved yet</span><button type="button" onclick={() => { picks = {}; }}>Discard</button><Act kind="primary" busy="Trying it…" run={save}>Save {count(changed.length, 'change')}</Act></div>{/if}
  </section>
  <Attacks {card} {w} {may} />
  <Jobs {card} {w} {may} />
  <p class="quiet">{w.disks ? 'Log files, and what may be done without asking, are in the settings file on the server.' : 'Update this server to choose here also disks, databases, certificates and backups.'}</p>
{/if}
