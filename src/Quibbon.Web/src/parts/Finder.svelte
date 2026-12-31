<script lang="ts">
  import type { Filter } from '../lib/filter.svelte.ts';
  import { periods } from '../lib/filter.ts';
  /** types: the id and the name of each. found and of: how many entries fit, and how many there are. */
  let { filter, types, found, of }: { filter: Filter; types: [string, string][]; found: number; of: number } = $props();
</script>
<div class="finder" role="search">
  <input type="search" aria-label="Search" placeholder="Search, for example an IP address" maxlength="200" autocomplete="off" autocapitalize="none" spellcheck="false" bind:value={filter.text}>
  {#if types.length > 1 || filter.type}<select aria-label="Type" bind:value={filter.type}><option value="">All types</option>{#each types as [id, name] (id)}<option value={id}>{name}</option>{/each}</select>{/if}
  <select aria-label="Date" bind:value={filter.period}>{#each Object.entries(periods) as [id, name] (id)}<option value={id}>{name}</option>{/each}</select>
  {#if filter.period === 'dates'}<div class="dates"><input type="date" aria-label="First day" bind:value={filter.from}><span class="quiet">to</span><input type="date" aria-label="Last day" bind:value={filter.to}></div>{/if}
  <span class="quiet" role="status">{filter.isOn ? `${found} of ${of}` : ''}</span>
  {#if filter.isOn}<button type="button" class="small" onclick={() => filter.clear()}>Clear filters</button>{/if}
</div>
