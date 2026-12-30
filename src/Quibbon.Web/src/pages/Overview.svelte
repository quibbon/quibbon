<script lang="ts">
  import { app, link, periods, refresh, type Period } from '../lib/app.svelte.ts';
  import { count, isOpen, percent, plain, size, speed, waits } from '../lib/text.ts';
  import { longTime } from '../lib/trends.ts';
  import type { Card, State } from '../lib/types.ts';
  import Chart, { type Mark } from '../parts/Chart.svelte';
  import Chip from '../parts/Chip.svelte';
  import Meter from '../parts/Meter.svelte';
  import NewThings from '../parts/NewThings.svelte';
  import Problems from '../parts/Problems.svelte';
  import Identified from '../parts/Identified.svelte';
  import Tokens from '../parts/Tokens.svelte';
  import Urgent from '../parts/Urgent.svelte';
  import Wave from '../parts/Wave.svelte';
  let { card, state }: { card: Card; state: State } = $props();

  const open = $derived(state.incidents.filter(isOpen).map(i => ({ ...i, of: card.name })));
  const now = $derived(state.now), m = $derived(now?.machine), history = $derived(state.history), times = $derived(history.map(h => Date.parse(h.at)));
  const long = $derived(app.trends?.server === card.name && app.period !== 'hour' ? longTime(app.trends.hours, periods[app.period][1]) : null);
  const isLong = $derived(app.period !== 'hour' && app.trends?.server === card.name);
  const traffic = $derived(Math.max(1024, ...history.flatMap(h => [h.networkIn ?? 0, h.networkOut ?? 0])));
  const hasNetwork = $derived(history[0]?.networkIn != null);
  // What changed, and when a problem began, at its moment in the charts.
  const marks = $derived<Mark[]>([...(app.timeline ?? []).map(c => ({ at: Date.parse(c.lastAt), text: c.title })), ...state.incidents.filter(i => i.isProblem && i.openedAt).map(i => ({ at: Date.parse(i.openedAt!), text: i.title, isBad: true }))]);
  const names: Record<string, string> = { running: 'Running', stopped: 'Stopped', notFound: 'Not found', stoppedOnPurpose: 'Stopped on purpose' };
  const forecast = (disk: string) => now?.forecasts?.find(f => f.name === disk);
  const share = (up: number) => up === 1 ? 'always up' : `up ${(Math.floor(up * 1e4) / 100).toFixed(2)}%`;
  const also = $derived((now?.watches ?? []).filter(w => w.findings.length + w.lines.length > 0 || w.problem));
  const kindOf = (value: number) => value >= 95 ? 'bad' : value >= 85 ? 'warn' : '';
</script>
<Urgent list={open.filter(waits)} />
{#if open.some(i => !waits(i))}<section class="card"><header><h2>Also open</h2></header><div class="body"><Problems list={open.filter(i => !waits(i)).slice(0, 8)} /></div></section>{/if}
<NewThings {card} {state} />
{#if !now || !m}<p class="quiet">The first measurements appear in a moment.</p>{:else}
  <div class="stats">
    <section class="card figure"><div><span>CPU</span><b class={kindOf(m.cpuPercent)}>{percent(m.cpuPercent)}</b></div><Wave values={history.map(h => h.cpu)} /><div class="more"><Meter value={m.cpuPercent} /></div></section>
    <section class="card figure"><div><span>Memory</span><b class={kindOf(m.memoryPercent)}>{percent(m.memoryPercent)}</b></div><Wave values={history.map(h => h.memory)} kind="memory" /><div class="more"><Meter value={m.memoryPercent} /><span class="quiet">{size(m.memoryAvailableBytes)} of {size(m.memoryTotalBytes)} free</span></div></section>
    {#each m.disks as d (d.name)}{@const full = forecast(d.name)}<section class="card figure"><div><span>Disk {d.name}</span><b class={kindOf(d.usedPercent)}>{percent(d.usedPercent)}</b></div><div class="more"><Meter value={d.usedPercent} /><span class="quiet">{size(d.freeBytes)} of {size(d.totalBytes)} free</span>{#if full}<span class={full.days <= 14 ? 'warn' : 'quiet'}>Full in about {count(Math.max(1, Math.round(full.days)), 'day')}</span>{/if}</div></section>{/each}
  </div>
  {#if state.hasTrends}<div class="periods" role="group" aria-label="Time of the charts">{#each Object.entries(periods) as [id, [name]] (id)}<button type="button" aria-pressed={app.period === id} onclick={() => { app.period = id as Period; refresh(); }}>{name}</button>{/each}</div>{/if}
  {#if isLong && !long}<section class="card"><div class="body"><p class="quiet">There is not enough to show yet. One value is kept for each hour, from now on.</p></div></section>
  {:else if long}
    <div class="pair">
      <Chart title="CPU and memory" times={long.times} top={100} format={percent} isLong {marks} lines={[{ name: 'cpu', label: 'CPU', values: long.cpu, highest: long.highestCpu }, { name: 'memory', label: 'Memory', values: long.memory }]} />
      <Chart title="Network" times={long.times} top={long.highestTraffic} format={speed} isLong {marks} lines={[{ name: 'in', label: 'In', values: long.in }, { name: 'out', label: 'Out', values: long.out }]} />
      {#if long.disks.length > 0}<Chart title={long.disks.length === 1 ? 'Disk' : 'Disks'} times={long.times} top={100} format={percent} isLong {marks} lines={long.disks.map((d, i) => ({ name: (['cpu', 'memory', 'in', 'out'] as const)[i]!, label: d.name, values: d.values }))} />{/if}
      {#if long.sites.length > 0}<section class="card"><header><h2>Websites in this time</h2></header><div class="body"><ul class="states">{#each long.sites as s (s.name)}<li><span>{s.name}</span><span class={s.up >= .999 ? 'good' : s.up >= .99 ? 'warn' : 'bad'}>{share(s.up)}{s.ms == null ? '' : `, ${Math.round(s.ms)} ms`}</span></li>{/each}</ul></div></section>{/if}
    </div>
  {:else if times.length > 1}
    <div class="pair">
      <Chart title="CPU and memory" {times} top={100} format={percent} {marks} lines={[{ name: 'cpu', label: 'CPU', values: history.map(h => h.cpu) }, { name: 'memory', label: 'Memory', values: history.map(h => h.memory) }]} />
      {#if hasNetwork}<Chart title="Network" {times} top={traffic} format={speed} {marks} lines={[{ name: 'in', label: 'In', values: history.map(h => h.networkIn ?? null) }, { name: 'out', label: 'Out', values: history.map(h => h.networkOut ?? null) }]} />{/if}
    </div>
  {/if}
  {#snippet choose()}{#if state.watched}<a class="text" href={link(card.name, 'watched')}>Choose what is watched</a>{/if}{/snippet}
  {#if now.services.length + now.websites.length === 0}{#if state.watched}<section class="card"><div class="body"><p>No service and no website is watched here yet. {@render choose()}</p></div></section>{/if}{:else}
    <div class="pair">
      {#if now.services.length > 0}<section class="card"><header><h2>Services</h2>{@render choose()}</header><div class="body"><ul class="states">{#each now.services as s (s.name)}<li><span>{plain(s.name)}</span><Chip kind={s.state === 'running' ? 'good' : s.state === 'stoppedOnPurpose' ? 'warn' : 'bad'} text={names[s.state] ?? s.state} /></li>{/each}</ul></div></section>{/if}
      {#if now.websites.length > 0}<section class="card"><header><h2>Websites</h2>{#if now.services.length === 0}{@render choose()}{/if}</header><div class="body"><ul class="states">{#each now.websites as w (w.name)}<li><span>{w.name}</span><Chip kind={w.up ? 'good' : 'bad'} text={w.up ? `${w.latencyMs} ms` : 'Down'} /></li>{/each}</ul></div></section>{/if}
    </div>
  {/if}
  {#if also.length > 0}<section class="card"><header><h2>Also watched</h2></header><div class="body lines">{#each also as w (w.id)}{#each w.findings as f, i (i)}<p class="warn">{f.title}</p>{/each}{#each w.lines as l, i (i)}<p>{l}</p>{/each}{#if w.problem}<p class="warn">{w.id} could not be read: {w.problem}</p>{/if}{/each}</div></section>{/if}
{/if}
<Tokens servers={[card]} />
<Identified servers={[card]} />
