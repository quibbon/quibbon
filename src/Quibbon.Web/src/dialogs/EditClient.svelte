<script lang="ts">
  // A client and its servers. Its people see everything on these servers, so a server of another client cannot be chosen by accident.
  import { app, call, message, noAnswer, refresh } from '../lib/app.svelte.ts';
  import { labelOf } from '../lib/text.ts';
  import type { Client } from '../lib/types.ts';
  import Dialog from '../parts/Dialog.svelte';
  /** client: null for a new one. others: the other clients, whose servers are taken. */
  let { client, others, done, close }: { client: Client | null; others: Client[]; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  let made = client && { ...client }, name = $state(client?.name ?? ''), problem = $state('');
  // svelte-ignore state_referenced_locally
  const has = new Set(client?.servers ?? []);
  // svelte-ignore state_referenced_locally
  let servers = $state(app.fleet.servers.filter(s => s.name !== 'local').map(s => ({ name: s.name, label: labelOf(s), isOn: has.has(s.name), owner: others.find(c => c.servers.includes(s.name))?.name ?? '' })));
  async function send(path: string, body: object) {
    const response = await call(path, body).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    return response?.ok ? response : null;
  }
  async function change() {
    // Kept, so that a second try after a mistake does not add the client twice.
    if (!made) {
      const response = await send('/clients', { name });
      if (!response) return false;
      made = { ...await response.json(), servers: [] };
    } else if (name.trim() !== made.name) {
      if (!await send(`/clients/${made.id}/name`, { name })) return false;
      made.name = name.trim();
    }
    for (const s of servers) {
      if (s.isOn === has.has(s.name)) continue;
      if (!await send(`/hub/servers/${encodeURIComponent(s.name)}/client`, { client: s.isOn ? made!.id : '' })) return false;
      if (s.isOn) has.add(s.name); else has.delete(s.name);
    }
    return true;
  }
  async function save() {
    const isDone = await change();
    // Also after half of it. Before closing, because the dialog has no "done" any more afterwards.
    done();
    refresh();
    if (isDone) close();
  }
</script>
<Dialog title={client ? `Change ${client.name}` : 'Add a client'} {close} {save} {problem} saveText={client ? 'Save' : 'Add'}>
  <label for="client-name">Name</label><input id="client-name" maxlength="60" required autocomplete="off" placeholder="Miller Bikes" bind:value={name}>
  {#if app.me?.isForCustomers}<p class="quiet">Then add its first owner as a person. The owner invites the others, and adds the servers.</p>{:else}<fieldset><legend>Servers</legend>{#each servers as s (s.name)}<label class="choice"><input type="checkbox" bind:checked={s.isOn} disabled={!!s.owner}><span>{s.label}{#if s.owner}{' '}<span class="quiet">belongs to {s.owner}</span>{/if}</span></label>{:else}<p class="quiet">There are none yet. Add them to the hub first.</p>{/each}</fieldset>
  <p class="quiet">The people of this client see everything about these servers, also older problems with their log lines, notes and answers of the AI. They see no other server.</p>{/if}
</Dialog>
