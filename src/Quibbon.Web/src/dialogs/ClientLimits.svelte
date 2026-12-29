<script lang="ts">
  // What a client may have. Everything here is optional, and empty means no limit.
  import { call, message, noAnswer } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { count, day, millions } from '../lib/text.ts';
  import type { Client } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { client, done, close }: { client: Client; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  let most = $state<number | null>(client.mostServers ?? null), ai = $state<number | null>(client.monthlyAi == null ? null : client.monthlyAi / 1e6), lastDay = $state(client.lastDay ?? ''), more = $state<number | null>(null), problem = $state('');
  async function send(path: string, body: object) {
    const response = await call(`/clients/${client.id}/${path}`, body).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    return response?.ok ? response : null;
  }
  async function save() {
    const response = await send('limits', { mostServers: most ?? null, monthlyAi: ai == null ? null : Math.round(ai * 1e6), lastDay: lastDay || null });
    if (!response) return;
    const { warning } = await response.json();
    done();
    close();
    if (warning) tell(warning, true);
  }
  async function grant() {
    if (!more || !await send('more-ai', { amount: Math.round(more * 1e6) })) return;
    done();
    close();
    tell(`${client.name} has ${more} million more for this month.`);
  }
</script>
<Dialog title="Limits of {client.name}" {close} {save} {problem}>
  <label for="most-servers">Servers at most</label><input id="most-servers" type="number" min="0" max="100000" step="1" placeholder="No limit" bind:value={most}>
  <p class="quiet">{client.name} has {count(client.servers.length, 'server')} now. A lower number takes none away.</p>
  <label for="monthly-ai">AI of the hub in a month, in million tokens</label><input id="monthly-ai" type="number" min="0" max="1000000000" step="any" placeholder="No limit" bind:value={ai}>
  <p class="quiet">For all servers of the client together, questions included. 0 means none. Written text counts more than read text, and what the AI remembers counts less, because that is how it is paid. A server with a model of its own does not use this.</p>
  {#if client.ai}{@const use = client.ai}
    <p class="quiet">This month: {use.isEstimated ? 'about ' : ''}{millions(use.counted)}{#if use.amount != null}{' '}of {millions(use.amount)} million used, which is {use.percent}%{:else}{' '}million used{/if}, in {count(use.answers, 'answer')}. It starts again on {day(use.resetsOn)}.{#if use.granted}{' '}{millions(use.granted)} million of it were granted for this month only.{/if}{#if use.isEstimated}{' '}Part of it is an estimate, because the model did not say.{/if}</p>
    {#if client.monthlyAi != null}<label for="more-ai">More for this month only, in million tokens</label><div class="row"><input id="more-ai" type="number" min="0" step="any" bind:value={more}><Act kind="" run={grant}>Grant</Act></div>{/if}
  {/if}
  <label for="last-day">Last day with access</label><input id="last-day" type="date" min="2020-01-01" max="2999-12-31" bind:value={lastDay}>
  <p class="quiet">For a trial, for example. After this day (UTC), the people of the client see no servers and get no alerts, and the hub gives its servers no AI. Nothing is deleted, the servers go on watching themselves, and your team sees everything. A later day brings it all back at once.</p>
</Dialog>
