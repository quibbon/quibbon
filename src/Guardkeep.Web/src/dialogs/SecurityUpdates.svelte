<script lang="ts">
  import { onMount } from 'svelte';
  import { app, call, message, nameOf, noAnswer, refresh } from '../lib/app.svelte.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { close }: { close: () => void } = $props();
  interface Offer { name: string; preview: string; problem?: string }
  let plan = '', offers = $state.raw<Offer[] | null>(null), chosen = $state<Record<string, boolean>>({}), problem = $state('');
  const canStart = $derived(offers?.some(o => !o.problem) ?? false);
  onMount(async () => {
    const response = await call('/hub/updates/look', {}).catch(() => null);
    if (!response?.ok) { problem = 'The servers could not be asked. Try again.'; offers = []; return; }
    const answer: { plan: string; servers: Offer[] } = await response.json();
    plan = answer.plan;
    chosen = Object.fromEntries(answer.servers.filter(s => !s.problem).map(s => [s.name, true]));
    offers = answer.servers;
  });
  const label = (name: string) => app.fleet.servers.some(c => c.name === name) ? nameOf(name) : name;
  async function start() {
    const servers = Object.keys(chosen).filter(n => chosen[n]);
    if (servers.length === 0) { problem = 'Choose at least one server.'; return; }
    const response = await call('/hub/updates/start', { plan, servers }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    refresh();
  }
</script>
<Dialog title="Install security updates" {close} save={start} saveText="Install" busyText="Starting…" canSave={canStart} {problem}>
  {#if offers === null}<p class="quiet" role="status">Asking the servers what they would install…</p>{:else}
    {#each offers as o (o.name)}{#if o.problem}<p><b>{label(o.name)}</b> <span class="quiet">{o.problem}</span></p>{:else}<div><label class="choice"><input type="checkbox" bind:checked={chosen[o.name]}><b>{label(o.name)}</b></label><pre>{o.preview}</pre></div>{/if}{/each}
    {#if canStart}<p class="quiet">One server after the other. After each, the hub watches it for five minutes, and stops everything at the first new problem. Services that use the updated packages restart. No server reboots.</p>{/if}
  {/if}
</Dialog>
