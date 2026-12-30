<script lang="ts">
  import { app } from '../lib/app.svelte.ts';
  import { passkeys, remove, type Passkey } from '../lib/entrance.svelte.ts';
  import { showMyCode } from '../lib/team.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { since } from '../lib/text.ts';
  import AddDevice from '../dialogs/AddDevice.svelte';
  import AddPasskey from '../dialogs/AddPasskey.svelte';
  import Act from './Act.svelte';
  import Chip from './Chip.svelte';
  let all = $state.raw<Passkey[] | null>(null), problem = $state('');
  async function read() {
    try { [all, problem] = [await passkeys(), '']; } catch (e) { problem = why(e); }
  }
  read();
  async function drop(p: Passkey) {
    const text = p.isThis ? 'You signed in with it here, so you are signed out at once. You then need another one of your passkeys.' : 'Whoever signed in with it is signed out at once.';
    if (!await ask(`Remove ${p.name}?`, `${text} You confirm this with one of your passkeys.`, 'Remove', true)) return;
    try { await remove(p.id); tell('The passkey is removed. You can delete it on the device too.'); } catch (e) { tell(why(e), true); }
    await read();
  }
</script>
<section class="card"><header><h2>Passkeys</h2><div class="row"><button type="button" class="small" onclick={() => open(AddDevice, { done: read })}>Add another device</button><button type="button" class="small" onclick={() => open(AddPasskey, { done: read })}>Add a passkey</button></div></header><div class="body">
  {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !all}<p class="quiet" role="status">Loading…</p>{:else}
    <ul class="items">{#each all as p (p.id)}<li><div><p class="row"><b>{p.name}</b>{#if p.isThis}<Chip text="Used here" />{/if}</p><p class="quiet">Added {since(p.addedAt, app.now)}{p.lastUsed ? `, last used ${since(p.lastUsed, app.now)}` : ', never used'}</p></div>
      {#if all.length > 1}<Act run={() => drop(p)}>Remove</Act>{/if}</li>{/each}</ul>
    {#if all.length === 1}<p class="quiet">Add another device, for example your phone. If you lose the only one, you need a new link.</p>{/if}
    {#if app.me?.mayApprove}<p class="quiet">Does an owner ask for the code of your passkey? <Act run={async () => { try { await showMyCode(); } catch (e) { tell(why(e), true); } }}>Show my code</Act></p>{/if}{/if}</div></section>
