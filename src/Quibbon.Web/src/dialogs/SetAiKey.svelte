<script lang="ts">
  // A client's own key for the API of Anthropic. It goes in once, and nobody sees it again.
  import Dialog from '../parts/Dialog.svelte';
  import { why } from '../lib/passkey.ts';
  import { tell } from '../lib/talk.svelte.ts';
  /** keep: sends it, and fails with the reason. whose: such as "the servers of Miller". withPasskey: it asks for one first. */
  let { keep, whose, withPasskey = false, close }: { keep: (key: string) => Promise<unknown>; whose: string; withPasskey?: boolean; close: () => void } = $props();
  let key = $state(''), problem = $state('');
  async function save() {
    try { await keep(key.trim()); } catch (e) { problem = why(e); return; }
    key = '';
    close();
    tell('The key works and is in use now.');
  }
</script>
<Dialog title="Set an own AI key" {close} {save} {problem} saveText={withPasskey ? 'Confirm and test' : 'Test and keep'} busyText="Testing…">
  <label for="ai-key">API key of Anthropic</label><input id="ai-key" type="password" autocomplete="off" spellcheck="false" maxlength="400" required placeholder="sk-ant-api…" bind:value={key}>
  <p class="quiet">The AI then looks into the problems of {whose} with this key, and Anthropic sends its bill to the owner of the key. It is not used for anybody else.</p>
  <p class="quiet">Make a key only for this, with a monthly limit, in the Claude Console. It is tried with one small question before it is kept. Afterwards, only its last four characters are shown.{withPasskey ? ' You confirm with your passkey.' : ''}</p>
</Dialog>
