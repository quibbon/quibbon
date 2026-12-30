<script lang="ts">
  // The page to sign in at the address for clients. There is only the passkey, and a link that makes the first one, or one for another device.
  import { noAnswer, product } from '../lib/app.svelte.ts';
  import { entrance, invited, join, signIn } from '../lib/entrance.svelte.ts';
  import { canSign, deviceName, keeper, tooOld, why } from '../lib/passkey.ts';
  let person = $state(''), client = $state(''), name = $state(deviceName(navigator.userAgent)), problem = $state(''), isBusy = $state(false);
  // Also when somebody opens another link in the same tab.
  $effect(() => { if (entrance.code) look(); });
  async function look() {
    person = client = problem = '';
    try { const found = await invited(); [person, client] = [found.name, found.client ?? '']; } catch (e) { problem = explain(e); entrance.code = ''; }
  }
  const explain = (e: unknown) => e instanceof TypeError ? noAnswer : why(e);
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    isBusy = true;
    problem = '';
    try { await (person ? join(name) : signIn()); } catch (e) {
      problem = explain(e);
      // Then this device can sign in, and needs no other passkey.
      if (e instanceof Error && e.name === 'InvalidStateError') person = entrance.code = '';
    } finally { isBusy = false; }
  }
</script>
<main class="login">
  <form onsubmit={submit}>
    <p class="brand"><img src="/icon.svg" alt="" width="32" height="32">{product}</p>
    {#if person}
      <h1>Hello {person}</h1>
      {#if entrance.isDevice}<p>This adds this device to your account{client ? ` for ${client}` : ''}. Go on only if you made the code yourself.</p>{/if}
      <p class="quiet">Create a passkey for this page. From then on, your face, finger or screen lock signs you in. There is no password.</p>
      <p class="quiet">{keeper}</p>
      <label for="passkey-name">Name of the passkey</label>
      <input id="passkey-name" maxlength="40" required autocomplete="off" bind:value={name}>
      <p class="quiet">So that you know later which one it is.</p>
      <button class="primary" disabled={isBusy || !canSign}>Create a passkey</button>
    {:else}
      <h1>Sign in</h1>
      <p class="quiet">Your face, finger or screen lock is enough.</p>
      <button class="primary" disabled={isBusy || !canSign}>Sign in with your passkey</button>
    {/if}
    {#if problem || !canSign}<p class="bad" role="alert">{canSign ? problem : tooOld}</p>{/if}
    <p class="quiet"><a href="/guide" target="_blank" rel="noopener">How to use this page</a></p>
    {#if !person}<p class="quiet">No passkey on this device yet? Sign in on a device that has one, and choose "Add another device" under "Your account".</p>
      <p class="quiet">Are you new here, or is your only device gone? Ask the people who look after your servers for a link.</p>{/if}
  </form>
</main>
