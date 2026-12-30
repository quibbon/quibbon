<script lang="ts">
  // An owner adds somebody of their own organisation, or gives somebody a new link.
  import { copy } from '../lib/act.ts';
  import { why } from '../lib/passkey.ts';
  import { ownRoles, type ClientRole } from '../lib/roles.ts';
  import { change, type Invited } from '../lib/team.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { time } from '../lib/text.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { invited, hasMail, done, close }: { invited: Invited | null; hasMail: boolean; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  let made = $state.raw(invited), name = $state(''), role = $state<ClientRole>('look'), email = $state(''), isMailed = $state(true), problem = $state('');
  async function save() {
    problem = '';
    try { made = await change<Invited>({ what: 'add', name, role, email: email.trim(), mail: hasMail && isMailed && email.trim() !== '' }); done(); } catch (e) { problem = why(e); }
  }
</script>
{#if made?.sentTo}
  <Dialog title="The link is on its way" {close} cancelText="Close">
    <p>{made.name} gets an e-mail at <b>{made.sentTo}</b> with a link, and creates a passkey with it. It works once, until {time(made.until)}.</p>
  </Dialog>
{:else if made}
  <Dialog title="A link for {made.name}" {close} cancelText="Close">
    {#if made.problem}<p class="bad" role="alert">{made.problem}</p>{/if}
    <p>Send {made.name} this link. With it, they create a passkey on their own device. It works once, until {time(made.until)}, and is not shown again.</p>
    <pre class="break">{made.link}</pre>
    <div class="row"><Act kind="" run={async () => tell(await copy(made!.link!) ? 'The link is copied.' : 'It could not be copied. Mark it and copy it yourself.')}>Copy the link</Act></div>
    <p class="quiet">Whoever opens the link first gets the account, so send it only to {made.name}.</p>
  </Dialog>
{:else}
  <Dialog title="Add a person" {close} {save} {problem} saveText="Add with your passkey" busyText="Waiting for your device…">
    <label for="member-name">Name</label><input id="member-name" maxlength="30" required autocomplete="off" autocapitalize="none" spellcheck="false" placeholder="anna" bind:value={name}>
    <p class="quiet">Small letters, digits, dots and dashes. It appears next to everything the person approves.</p>
    <fieldset><legend>What they may do</legend>{#each Object.entries(ownRoles) as [id, r] (id)}<label class="choice"><input type="radio" name="member-role" value={id} bind:group={role}><span><b>{r.name}</b><br><span class="quiet">{r.text}</span></span></label>{/each}</fieldset>
    {#if role !== 'look'}<p class="quiet">When they have a passkey, you sign a new list for your servers. Until then, their approval counts nowhere.</p>{/if}
    <label for="member-email">E-mail address, if you like</label><input id="member-email" type="email" maxlength="254" autocomplete="off" placeholder="anna@example.com" bind:value={email}>
    {#if hasMail && email.trim()}<label class="choice"><input type="checkbox" bind:checked={isMailed}><span>Send the link to this address</span></label>{/if}
    <p class="quiet">It is also for alerts, which they switch on themselves.</p>
  </Dialog>
{/if}
