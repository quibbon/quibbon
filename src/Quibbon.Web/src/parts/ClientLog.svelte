<script lang="ts">
  // What happened with a client, the newest first. An administrator reads everything, and the people of the client what is theirs.
  import { call, message, noAnswer } from '../lib/app.svelte.ts';
  import { capital, time } from '../lib/text.ts';
  import type { LogEntry } from '../lib/types.ts';
  import Act from './Act.svelte';
  import Chip from './Chip.svelte';
  let { path }: { path: string } = $props();
  let entries = $state.raw<LogEntry[] | null>(null), older = $state<number | null>(null), problem = $state('');
  async function read() {
    const response = await call(older === null ? path : `${path}?before=${older}`).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (!response?.ok) return;
    const more: { entries: LogEntry[]; older: number | null } = await response.json();
    [entries, older] = [[...(entries ?? []), ...more.entries], more.older];
  }
  read();
</script>
{#if entries}{#if entries.length === 0}<p class="quiet">There is nothing yet.</p>{:else}
  <ul class="items">{#each entries as e, i (i)}<li><div><p class="break">{e.by || 'Whoever looks after your servers'} {e.what}</p><p class="quiet">{[capital(time(e.at)), e.server, e.detail].filter(Boolean).join(' · ')}</p></div>{#if e.isForTeam}<Chip text="Only your team sees this" />{/if}</li>{/each}</ul>{/if}
  {#if older !== null}<div class="row"><Act kind="" run={read}>Show older ones</Act></div>{/if}
{:else if !problem}<p class="quiet" role="status">Loading…</p>{/if}
{#if problem}<p class="bad" role="alert">{problem}</p>{/if}
