<script lang="ts">
  // A new account, or a new code for one. The person chooses the password, so nobody else ever knows it.
  import { copy } from '../lib/act.ts';
  import { call, message, noAnswer } from '../lib/app.svelte.ts';
  import { roles } from '../lib/roles.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { time } from '../lib/text.ts';
  import type { Client, Role } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  interface Invitation { name: string; code: string; until: string }
  /** invitation: what the server answered already. Null to add somebody. client: the id of the one that is chosen at first, or that the person belongs to. entrance: where the people of clients sign in, or nothing. */
  let { invitation, clients, client, entrance, hasAlerts = false, done, close }: { invitation: Invitation | null; clients: Client[]; client: string; entrance: string; hasAlerts?: boolean; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  let made = $state.raw(invitation), name = $state(''), role = $state<Role>('viewer'), problem = $state('');
  // svelte-ignore state_referenced_locally
  let owner = $state(client), email = $state('');
  const isLink = $derived(owner !== '' && entrance !== '');
  const address = $derived(made ? `${isLink ? entrance : location.origin}/#join/${made.code}` : '');
  async function save() {
    const response = await call('/accounts', { name, role: owner ? 'viewer' : role, client: owner, email: owner && hasAlerts ? email : '' }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (!response?.ok) return;
    made = await response.json();
    done();
  }
  const take = async (text: string, what: string) => tell(await copy(text) ? `${what} is copied.` : 'It could not be copied. Mark it and copy it yourself.');
</script>
{#if made && isLink}
  <Dialog title="A link for {made.name}" {close} cancelText="Close">
    <p>Send {made.name} this link. With it, they create a passkey on their own device, which then signs them in. It works once, until {time(made.until)}, and is not shown again.</p>
    <pre class="break">{address}</pre>
    <div class="row"><Act kind="" run={() => take(address, 'The link')}>Copy the link</Act></div>
    <p class="quiet">Whoever opens the link first gets the account, so send it only to {made.name}. You get a message when the passkey is added.</p>
  </Dialog>
{:else if made}
  <Dialog title="A code for {made.name}" {close} cancelText="Close">
    <p>Give {made.name} this code. With it, they choose a password. It works once, until {time(made.until)}, and is not shown again.</p>
    <pre class="break">{made.code}</pre>
    <p class="quiet">On the sign-in page, they choose "I have a code". If they reach this dashboard under the same address as you, the link opens it directly.</p>
    <div class="row"><Act kind="" run={() => take(made!.code, 'The code')}>Copy the code</Act><Act kind="" run={() => take(address, 'The link')}>Copy the link</Act></div>
    <p class="quiet">Whoever has the code gets the account, so send it only to {made.name}.</p>
  </Dialog>
{:else}
  <Dialog title="Add a person" {close} {save} {problem} saveText="Add" busyText="Adding…">
    <label for="person-name">Name</label><input id="person-name" maxlength="30" required autocomplete="off" autocapitalize="none" spellcheck="false" placeholder="anna" bind:value={name}>
    <p class="quiet">Small letters, digits, dots and dashes. It appears next to everything the person approves.</p>
    {#if clients.length > 0}<label for="person-client">Belongs to</label><select id="person-client" bind:value={owner}><option value="">Your team, who see all servers</option>{#each clients as c (c.id)}<option value={c.id}>{c.name}</option>{/each}</select>{/if}
    {#if owner}<p class="quiet">They see only the servers of this client, and can only look.</p>
      {#if hasAlerts}<label for="person-email">E-mail address for alerts, if you like</label><input id="person-email" type="email" maxlength="254" autocomplete="off" placeholder="anna@example.com" bind:value={email}><p class="quiet">They switch the alerts on themselves, under "Your account".</p>{/if}{:else}<fieldset><legend>Role</legend>{#each Object.entries(roles) as [id, r] (id)}<label class="choice"><input type="radio" name="role" value={id} bind:group={role}><span><b>{r.name}</b><br><span class="quiet">{r.text}</span></span></label>{/each}</fieldset>{/if}
  </Dialog>
{/if}
