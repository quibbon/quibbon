<script lang="ts">
  // Another device adds its own passkey with a code. This one shows the code, and who came with it.
  import { onDestroy } from 'svelte';
  import { copy } from '../lib/act.ts';
  import { deviceCode, endDeviceCode, makeDeviceCode, remove, type DeviceCode } from '../lib/entrance.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { time } from '../lib/text.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { done, close }: { done: () => void; close: () => void } = $props();
  let made = $state.raw<DeviceCode | null>(null), added = $state.raw<{ id: string; name: string } | null>(null), isOver = $state(false), problem = $state('');
  let timer = 0, isGone = false;
  async function save() {
    problem = '';
    try {
      const code = await makeDeviceCode();
      // Closed while the device was asking.
      if (isGone) return void endDeviceCode(code.id);
      [made, isOver] = [code, false];
      look(code.id);
    } catch (e) { problem = why(e); }
  }
  async function look(id: string) {
    try {
      const now = await deviceCode(id);
      if (isGone) return;
      if (now.added) { added = now.added; done(); return; }
      if (!now.isOpen) { isOver = true; return; }
    } catch { /* The next time, perhaps. */ }
    if (!isGone) timer = window.setTimeout(() => look(id), 2000);
  }
  async function drop() {
    problem = '';
    try { await remove(added!.id); } catch (e) { problem = why(e); return; }
    done();
    close();
    tell('The device is removed and signed out.');
  }
  // Nobody can use a code that is not on a screen any more.
  onDestroy(() => {
    isGone = true;
    clearTimeout(timer);
    if (made && !added && !isOver) endDeviceCode(made.id);
  });
</script>
{#if added}
  <Dialog title="The device is added" {close} {problem} cancelText="Close">
    <p role="status">Another device is signed in now, with the new passkey <b>{added.name}</b>.</p>
    <p>Was that not your device? Remove it at once, and tell the people who look after your servers.</p>
    <div class="row"><Act run={drop} busy="Waiting for your device…">Remove this device</Act></div>
  </Dialog>
{:else if made && !isOver}
  <Dialog title="Scan this with the other device" {close} cancelText="Close">
    <p>Scan it with the camera of your phone or tablet, open the page and create the passkey there. Keep this open until then.</p>
    <svg class="qr" role="img" aria-label="QR code with the link below" viewBox="0 0 {made.size} {made.size}"><path d={made.path} /></svg>
    <p class="quiet">Or open this link on the other device:</p>
    <pre class="break">{made.link}</pre>
    <div class="row"><Act kind="" run={async () => tell(await copy(made!.link) ? 'The link is copied.' : 'It could not be copied. Mark it and copy it yourself.')}>Copy the link</Act></div>
    <p class="quiet">It works once, until {time(made.until)}, and ends when you close this. Whoever opens it first gets into your account, so show it to nobody.</p>
  </Dialog>
{:else}
  <Dialog title="Add another device" {close} {save} {problem} saveText={isOver ? 'Make a new code' : 'Confirm'} busyText="Waiting for your device…">
    {#if isOver}<p class="warn" role="status">The code is not good any more.</p>{/if}
    <p>You get a QR code for your phone, tablet or another computer. That device then creates a passkey of its own. The ones that you have go on working.</p>
    <p class="quiet">First confirm with a passkey that you have.</p>
  </Dialog>
{/if}
