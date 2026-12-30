<script lang="ts">
  // Two steps with a button each, because some browsers want a click for each question to the device.
  import { add, allow } from '../lib/entrance.svelte.ts';
  import { keeper, why, type Question } from '../lib/passkey.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { done, close }: { done: () => void; close: () => void } = $props();
  let question = $state.raw<Question | null>(null), name = $state(''), problem = $state('');
  async function save() {
    problem = '';
    try {
      if (!question) { question = await allow(); return; }
      const allowed = question;
      question = null;
      await add(allowed, name);
      // First, because a closed dialog has forgotten whom to tell.
      done();
      close();
      tell('The passkey is added.');
    } catch (e) { problem = why(e); }
  }
</script>
<Dialog title="Add a passkey" {close} {save} {problem} saveText={question ? 'Create the passkey' : 'Confirm'} busyText="Waiting for your device…">
  {#if question}<p>Your browser now asks where to keep the new passkey, such as on a security key or on a phone nearby.</p>
    <p class="quiet">{keeper}</p>
  {:else}<label for="new-passkey">Name</label><input id="new-passkey" maxlength="40" required autocomplete="off" placeholder="Security key" bind:value={name}>
    <p class="quiet">This is for a security key, or a phone that this browser can reach. For any other device, choose "Add another device". First confirm with a passkey that you have.</p>{/if}
</Dialog>
