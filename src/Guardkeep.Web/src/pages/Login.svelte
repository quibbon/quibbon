<script lang="ts">
  import { onMount } from 'svelte';
  import { call, isPhone, noAnswer, product, refresh } from '../lib/app.svelte.ts';
  import { canSign, phone, signIn } from '../lib/phone.svelte.ts';
  let token = $state(''), problem = $state(''), isBusy = $state(false);
  let field = $state<HTMLInputElement>();
  // In the viewer, the address begins with the name that the person gave the server.
  const server = location.hostname.endsWith('.localhost') ? location.hostname.slice(0, -'.localhost'.length) : '';
  onMount(() => field?.focus());
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    isBusy = true;
    problem = '';
    try {
      if (isPhone) return await signIn();
      const response = await call('/login', { token });
      if (!response.ok) { problem = 'That is not the token.'; return; }
      token = '';
      await refresh();
    } catch { problem = noAnswer; } finally { isBusy = false; }
  }
</script>
<main class="login">
  <form onsubmit={submit}>
    <p class="brand"><img src="/icon.svg" alt="" width="32" height="32">{product}</p>
    {#if isPhone}
      <h1>{phone.isAdding ? 'Add this phone' : 'Sign in'}</h1>
      <p class="quiet">{phone.isAdding ? 'The phone creates a passkey and keeps it. From then on, your face, finger or screen lock opens the dashboard.' : 'With the passkey of this phone. A new phone is added on the server with "sudo guardkeep add-phone NAME".'}</p>
      <button class="primary" disabled={isBusy || !canSign}>{phone.isAdding ? 'Create a passkey' : 'Sign in'}</button>
      {#if phone.problem || !canSign}<p class="bad" role="alert">{canSign ? phone.problem : 'This browser is too old for passkeys. Update it, or use another one.'}</p>{/if}
    {:else}
      <h1>{server || 'Sign in'}</h1>
      <label for="token">Dashboard token</label>
      <input id="token" type="password" autocomplete="current-password" required bind:value={token} bind:this={field}>
      <button class="primary" disabled={isBusy}>Open dashboard</button>
      {#if problem}<p class="bad" role="alert">{problem}</p>{/if}
      <p class="quiet">Every server has a token of its own. To see it, run this on {server || 'the server'}:</p>
      <pre>sudo guardkeep token</pre>
      <p class="quiet">On a Windows server it is in <code>C:\ProgramData\guardkeep\data\dashboard-token</code>.</p>
    {/if}
  </form>
</main>
