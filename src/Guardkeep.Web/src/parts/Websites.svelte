<script lang="ts">
  import { app, isPhone } from '../lib/app.svelte.ts';
  import { daysOf, hours } from '../lib/lately.svelte.ts';
  import { labelOf } from '../lib/text.ts';
  import Chip from './Chip.svelte';
  const sites = $derived(app.fleet.servers.flatMap(s => s.outside.map(w => ({ ...w, of: s.name, server: labelOf(s) }))));
  $effect(() => hours.ask(app.fleet.servers.filter(s => s.outside.length > 0)));
  const share = (up: number) => up === 1 ? '100%' : `${(Math.floor(up * 1e4) / 100).toFixed(2)}%`;
</script>
{#if sites.length > 0}
  <section class="card"><header><h2>Websites</h2><span class="quiet">Visited from the hub</span></header>
    <div class="body">{#each sites as w (`${w.of}/${w.name}`)}
      {@const days = isPhone ? [] : daysOf(hours.of[w.of], w.name)}{@const checks = days.reduce((n, d) => n + d.checks, 0)}{@const up = days.reduce((n, d) => n + d.up, 0)}
      <div class="uptime"><span>{w.name}<br><span class="quiet">{w.server}{w.note ? `. ${w.note}` : ''}</span></span>
        {#if checks > 0}<span class="days" role="img" aria-label="Up {share(up / checks)} of the last 30 days">{#each days as d, i (i)}<i class={d.checks === 0 ? '' : d.up === d.checks ? 'good' : d.up / d.checks >= .95 ? 'warn' : 'bad'}></i>{/each}</span><span class="broad">{share(up / checks)}</span>{:else}<span class="broad"></span><span class="broad"></span>{/if}
        <Chip kind={w.isUp === null ? 'quiet' : w.isUp ? 'good' : 'bad'} text={w.isUp === null ? 'Not checked' : w.isUp ? `${w.latencyMs} ms` : 'Down'} /></div>
    {/each}{#if !isPhone && Object.keys(hours.of).length > 0}<p class="quiet">The bars are the last 30 days, as the server itself measured them.</p>{/if}</div>
  </section>
{/if}
