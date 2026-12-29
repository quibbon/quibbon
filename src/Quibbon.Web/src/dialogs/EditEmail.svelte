<script lang="ts">
  import { call, message, noAnswer } from '../lib/app.svelte.ts';
  import type { Account } from '../lib/types.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { account, hasMail, done, close }: { account: Account; hasMail: boolean; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  let email = $state(account.email ?? ''), problem = $state('');
  async function save() {
    const response = await call(`/accounts/${account.id}/email`, { email }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (!response?.ok) return;
    done();
    close();
  }
</script>
<Dialog title="E-mail for {account.name}" {close} {save} {problem}>
  <label for="person-email">E-mail address</label><input id="person-email" type="email" maxlength="254" autocomplete="off" placeholder="anna@example.com" bind:value={email}>
  <p class="quiet">Alerts about the servers of their client go there. {account.name} switches them on under "Your account", and again after each change here. Leave it empty for none.</p>
  {#if !hasMail}<p class="quiet">This hub sends no e-mail yet. Set "email" in its settings first.</p>{/if}
</Dialog>
