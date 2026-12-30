<script lang="ts">
  import { app, inGroups, isEntrance, isGrouped, isPhone, link, openProblems, product } from '../lib/app.svelte.ts';
  import { open } from '../lib/talk.svelte.ts';
  import { count, health, labelOf, percent, size, speed, waits } from '../lib/text.ts';
  import type { Card } from '../lib/types.ts';
  import Chip from '../parts/Chip.svelte';
  import Icon from '../parts/Icon.svelte';
  import Meter from '../parts/Meter.svelte';
  import Urgent from '../parts/Urgent.svelte';
  import Problems from '../parts/Problems.svelte';
  import MyAccess from '../parts/MyAccess.svelte';
  import Identified from '../parts/Identified.svelte';
  import Tokens from '../parts/Tokens.svelte';
  import Wave from '../parts/Wave.svelte';
  import Updates from '../parts/Updates.svelte';
  import Websites from '../parts/Websites.svelte';
  import LatestChanges from '../parts/LatestChanges.svelte';
  import AddServer from '../dialogs/AddServer.svelte';
  import AddOwnServer from '../dialogs/AddOwnServer.svelte';
  import Groups from '../dialogs/Groups.svelte';

  const servers = $derived(app.fleet.servers), connected = $derived(servers.filter(s => s.online).length);
  const list = $derived(openProblems().sort((a, b) => Date.parse(b.openedAt ?? '') - Date.parse(a.openedAt ?? '')));
  const waiting = $derived(list.filter(waits)), others = $derived(list.filter(i => !waits(i)));
  const isMeasured = (s: Card) => s.online && s.memory > 0;
  const worst = (key: 'cpu' | 'memory' | 'fullestDisk') => servers.filter(isMeasured).reduce<Card | null>((most, s) => most === null || s[key] > most[key] ? s : most, null);
  const figures = $derived(([['Highest CPU', 'cpu'], ['Highest memory', 'memory'], ['Fullest disk', 'fullestDisk']] as const).map(([name, key]) => ({ name, key, card: worst(key) })));
  let group = $state('');
  const shown = $derived(inGroups().filter(([name]) => group === '' || name === group || (group === '-' && name === '')).flatMap(([, list]) => list));
  const hasEnded = $derived(app.me?.access?.hasEnded === true);
  const isOwner = $derived(isEntrance && app.me?.isOwner === true && !hasEnded);
  const notes = (s: Card) => [s.updateNotice, s.online && !app.isClient && s.version && s.version !== app.version ? `version ${s.version}, the hub has ${app.version}` : null].filter(Boolean);
</script>
{#if !isPhone}
  <div class="head"><div><h1>Overview</h1>{#if !hasEnded}<p class="about">{connected} of {count(servers.length, 'server')} connected, {app.say(waiting.length === 0 ? 'nothing needs you' : waiting.length === 1 ? '1 problem needs you' : `${waiting.length} problems need you`)}</p>{/if}</div>
    {#if app.isAdmin}<div class="row"><button type="button" onclick={() => open(Groups)}>{isGrouped() ? 'Change groups' : 'Put servers in groups'}</button>{#if !app.me?.isForCustomers}<button type="button" onclick={() => open(AddServer)}><Icon name="plus" />Add a server</button>{/if}</div>{:else if isOwner}<button type="button" onclick={() => open(AddOwnServer)}><Icon name="plus" />Add a server</button>{/if}</div>
{:else}<h1 class="unseen">Servers</h1>{/if}
{#if hasEnded}<MyAccess />{:else if app.isClient && servers.length === 0}<section class="card"><div class="body"><p>There are no servers for you here yet.</p><p class="quiet">{isOwner ? 'Choose "Add a server" to add your first one. It takes one command on the server.' : `Whoever runs this ${product} adds them. They appear here by themselves.`}</p></div></section>{/if}
{#if !hasEnded}
{#if app.me?.mustSign && isOwner}<p class="card body">The people of your organisation have changed, and your servers do not know that yet. <a class="text" href={link('fleet', 'people')}>Look at the list and sign it</a></p>{/if}
<Urgent list={waiting} />
{#if !isPhone}
  <section class="card figures" aria-label="In short">
    <div class="figure"><span>Connected</span><b class={connected === servers.length ? '' : 'bad'}>{connected} of {servers.length}</b><span>servers</span></div>
    <div class="figure"><span>Open problems</span><b class={waiting.length > 0 ? 'warn' : ''}>{list.length}</b><span>{app.say(waiting.length === 1 ? '1 needs you' : `${waiting.length} need you`)}</span></div>
    {#each figures as f (f.key)}{#if f.card}<div class="figure"><span>{f.name}</span><b class={f.card[f.key] >= 95 ? 'bad' : f.card[f.key] >= 85 ? 'warn' : ''}>{percent(f.card[f.key])}</b><span>{labelOf(f.card)}</span></div>{/if}{/each}
  </section>
{/if}
<section class="card" aria-label="Servers">
  {#if !isPhone}<header><h2>Servers</h2>{#if isGrouped()}<label class="row"><span class="unseen">Group</span><select bind:value={group}><option value="">All groups</option>{#each inGroups() as [name] (name)}<option value={name || '-'}>{name || 'Without a group'}</option>{/each}</select></label>{/if}</header>{/if}
  <div class="wide broad"><table class="linked">
    <thead><tr><th scope="col">Server</th>{#if isGrouped()}<th scope="col" class="optional">Group</th>{/if}<th scope="col">Status</th><th scope="col">CPU, last hour</th><th scope="col">Memory</th><th scope="col">Fullest disk</th><th scope="col" class="optional">Network</th></tr></thead>
    <tbody>{#each shown as s (s.name)}
      <tr><th scope="row"><a href={link(s.name)}>{labelOf(s)}</a><br><span class="quiet">{s.os || s.system || ''}{s.name === 'local' ? ', hub' : ''}</span>{#each notes(s) as n (n)}<br><span class="warn">{n}</span>{/each}</th>
        {#if isGrouped()}<td class="optional">{s.group || ''}</td>{/if}
        <td><Chip kind={health(s).kind} text={app.say(health(s).short)} /></td>
        {#if isMeasured(s)}
          <td><div class="row"><span class="number">{percent(s.cpu)}</span><Wave values={s.trend ?? []} top={Math.max(50, ...(s.trend ?? []))} /></div></td>
          <td><div class="measure"><span>{percent(s.memory)}</span><Meter value={s.memory} /></div></td>
          <td><div class="measure"><span>{percent(s.fullestDisk)}</span><Meter value={s.fullestDisk} /></div>{#if (s.diskFree ?? 0) > 0}<span class="quiet">{size(s.diskFree!)} free</span>{/if}</td>
          <td class="optional quiet">{#if s.networkIn != null}In {speed(s.networkIn)}<br>Out {speed(s.networkOut ?? 0)}{/if}</td>
        {:else}<td colspan="4" class="quiet">{s.isClosed && s.online ? 'Only its customer sees more' : s.online ? 'No measurements yet' : s.problem || app.say(health(s, app.now).text)}</td>{/if}</tr>
    {/each}</tbody></table></div>
  <div class="narrow body"><ul class="items">{#each shown as s (s.name)}
    <li><a class="problem" href={link(s.name)}><span><b>{labelOf(s)}</b><span class="quiet">{isMeasured(s) ? `CPU ${percent(s.cpu)}, mem ${percent(s.memory)}, disk ${percent(s.fullestDisk)}` : s.isClosed && s.online ? 'Only its customer sees more' : s.online ? 'No measurements yet' : app.say(health(s, app.now).text)}</span></span></a><Chip kind={health(s).kind} text={app.say(health(s).short)} /></li>{/each}</ul></div>
</section>
{#if others.length > 0}<section class="card"><header><h2>Also open</h2><a class="text" href={link('fleet', 'problems')}>All problems</a></header><div class="body"><Problems list={others.slice(0, 6)} isNamed /></div></section>{/if}
<div class="pair even"><Websites />{#if !isPhone}<LatestChanges />{/if}</div>
{#if app.isClient}<Tokens {servers} />{:else}<div class="pair"><Tokens {servers} /><Updates run={app.fleet.updates} /></div>{/if}
<Identified {servers} />
{/if}
