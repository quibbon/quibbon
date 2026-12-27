<script lang="ts">
  import { app, call, go, link, message, noAnswer, product } from '../lib/app.svelte.ts';
  import Command from '../parts/Command.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { close }: { close: () => void } = $props();
  let name = $state(''), line = $state(''), problem = $state('');
  async function add() {
    const response = await call('/hub/servers', { name, line }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    // As soon as it is connected, the page shows what runs there.
    app.fresh = name;
    go(link(name, 'watched'));
  }
</script>
<Dialog title="Add a server" {close} save={add} saveText="Add" busyText="Adding…" {problem}>
  <p>1. Run this on the server, where {product} is installed:</p>
  <Command text="sudo guardkeep join-hub {app.fleet.id}" />
  {#if app.fleet.port}
    <p class="quiet">The hub then calls the server. If the server is behind a router, let it call the hub instead, with the address of the hub in place of HUB:</p>
    <Command text="sudo guardkeep join-hub HUB:{app.fleet.port}/{app.fleet.id}" />
  {/if}
  <p class="quiet">With <code>--manage</code> at the end, you can also approve fixes for it here. On Windows, docs/install.md has the command.</p>
  <p class="quiet">Unless the server has an LLM of its own, it uses the one of this hub. Parts of its logs then go there, also when that LLM is an outside service.</p>
  <p>2. Give it a name, and paste the line that the command shows:</p>
  <label for="new-name">Name</label>
  <input id="new-name" bind:value={name} maxlength="41" placeholder="web1" required pattern="[a-z0-9][a-z0-9.\-]*" title="Small letters, digits, dots and dashes" autocomplete="off">
  <label for="new-line">Line from the server</label>
  <input id="new-line" bind:value={line} maxlength="400" required autocomplete="off">
</Dialog>
