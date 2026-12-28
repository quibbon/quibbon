<script lang="ts">
  import { app, call, cardOf, message, noAnswer, refresh } from '../lib/app.svelte.ts';
  import { labelOf } from '../lib/text.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { close }: { close: () => void } = $props();
  const servers = app.fleet.servers.map(s => ({ name: s.name, label: labelOf(s) })), names = [...new Set(app.fleet.servers.map(s => s.group).filter(Boolean))];
  let groups = $state<Record<string, string>>(Object.fromEntries(app.fleet.servers.map(s => [s.name, s.group ?? '']))), problem = $state('');
  async function save() {
    for (const { name } of servers) {
      const text = groups[name]?.trim() ?? '';
      if (text === (cardOf(name)?.group ?? '')) continue;
      const response = await call(`/hub/servers/${encodeURIComponent(name)}/group`, { text }).catch(() => null);
      if (!response?.ok) { problem = response ? await message(response) : noAnswer; return; }
    }
    close();
    refresh();
  }
</script>
<Dialog title="Groups of servers" {close} {save} {problem}>
  <p class="quiet">Such as a customer or a place. Servers with the same group are shown together, and the AI knows the groups too.</p>
  <datalist id="group-names">{#each names as n (n)}<option value={n}></option>{/each}</datalist>
  {#each servers as s, i (s.name)}<div class="two"><label for="group-{i}">{s.label}</label><input id="group-{i}" list="group-names" maxlength="40" autocomplete="off" placeholder="No group" bind:value={groups[s.name]}></div>{/each}
</Dialog>
