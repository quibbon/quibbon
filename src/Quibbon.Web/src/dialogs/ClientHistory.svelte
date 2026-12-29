<script lang="ts">
  import type { Client } from '../lib/types.ts';
  import ClientLog from '../parts/ClientLog.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { client, close }: { client: Client; close: () => void } = $props();
</script>
<Dialog title="What happened with {client.name}" {close} cancelText="Close">
  <ClientLog path="/clients/{client.id}/log" />
  <p class="quiet">The people of the client see their part of it under "Your account", without the names of your team. What somebody approved on the server itself, and not here, is only in the audit log of that server.</p>
</Dialog>
