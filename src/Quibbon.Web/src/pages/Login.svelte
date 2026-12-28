<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { call, isPhone, message, noAnswer, product, refresh } from '../lib/app.svelte.ts';
  import { canSign, phone, signIn } from '../lib/phone.svelte.ts';
  import { codeIn, roles } from '../lib/roles.ts';
  import type { Role } from '../lib/types.ts';
  type Way = 'token' | 'account' | 'code';
  // What this browser used last. Whoever has no account never sees more than the token.
  const key = 'quibbon-way';
  let way = $state<Way>(codeIn(location.hash) ? 'code' : localStorage.getItem(key) === 'account' ? 'account' : 'token');
  let token = $state(''), name = $state(''), password = $state(''), again = $state(''), code = $state(codeIn(location.hash)), problem = $state(''), isBusy = $state(false);
  /** Whose code it is, once the server knows it. */
  let invited = $state.raw<{ name: string; role: Role } | null>(null);
  let field = $state<HTMLInputElement>();
  // In the viewer, the address begins with the name that the person gave the server.
  const server = location.hostname.endsWith('.localhost') ? location.hostname.slice(0, -'.localhost'.length) : '';
  // The viewer opened this hub in place of a server that does not answer the PC.
  const opened = server && /^\?for=([a-z0-9-]{1,41})$/.exec(location.search)?.[1] || '';
  onMount(() => { field?.focus(); if (code && !isPhone) look(); });
  async function choose(to: Way) {
    way = to;
    problem = password = again = '';
    invited = null;
    await tick();
    field?.focus();
  }
  async function look() {
    const response = await call('/invited', { code: code.trim() });
    if (!response.ok) { problem = await message(response); return; }
    invited = await response.json();
    await tick();
    field?.focus();
  }
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    isBusy = true;
    problem = '';
    try {
      if (isPhone) return await signIn();
      if (way === 'code' && !invited) return await look();
      if (way === 'code' && password !== again) { problem = 'The two passwords are not the same.'; return; }
      const response = await (way === 'token' ? call('/login', { token }) : way === 'account' ? call('/login', { name, password }) : call('/join', { code: code.trim(), password }));
      if (!response.ok) { problem = await message(response, way === 'token' ? 'That is not the token.' : undefined); return; }
      localStorage.setItem(key, way === 'token' ? 'token' : 'account');
      if (codeIn(location.hash)) history.replaceState(null, '', location.pathname);
      else if (opened) history.replaceState(null, '', location.pathname + location.hash);
      token = password = again = '';
      await refresh();
    } catch { problem = noAnswer; } finally { isBusy = false; }
  }
</script>
<main class="login">
  <form onsubmit={submit}>
    <p class="brand"><img src="/icon.svg" alt="" width="32" height="32">{product}</p>
    {#if isPhone}
      <h1>{phone.isAdding ? 'Add this phone' : 'Sign in'}</h1>
      <p class="quiet">{phone.isAdding ? 'The phone creates a passkey and keeps it. From then on, your face, finger or screen lock opens the dashboard.' : 'With the passkey of this phone. A new phone is added on the server with "sudo quibbon add-phone NAME".'}</p>
      <button class="primary" disabled={isBusy || !canSign}>{phone.isAdding ? 'Create a passkey' : 'Sign in'}</button>
      {#if phone.problem || !canSign}<p class="bad" role="alert">{canSign ? phone.problem : 'This browser is too old for passkeys. Update it, or use another one.'}</p>{/if}
    {:else}
      <h1>{way === 'code' ? invited ? `Hello ${invited.name}` : 'Use your code' : server || 'Sign in'}</h1>
      {#if opened && way !== 'code'}<p>This PC cannot reach <b>{opened}</b> itself, so it opens on your hub. {#if way === 'token'}Use the token of <b>{server}</b> here, not the one of {opened}.{:else}Sign in to <b>{server}</b> here.{/if}</p>{/if}
      {#if way === 'token'}
        <label for="token">Dashboard token</label>
        <input id="token" type="password" autocomplete="current-password" required bind:value={token} bind:this={field}>
      {:else if way === 'account'}
        <label for="name">Name</label>
        <input id="name" autocomplete="username" autocapitalize="none" spellcheck="false" maxlength="30" required bind:value={name} bind:this={field}>
        <label for="password">Password</label>
        <input id="password" type="password" autocomplete="current-password" maxlength="200" required bind:value={password}>
      {:else if !invited}
        <label for="code">Code from your administrator</label>
        <input id="code" autocomplete="off" autocapitalize="none" spellcheck="false" maxlength="64" required bind:value={code} bind:this={field}>
      {:else}
        <p class="quiet">Choose a password for this dashboard. Your role is {roles[invited.role].name.toLowerCase()}.</p>
        <input type="text" autocomplete="username" value={invited.name} hidden>
        <label for="password">Password</label>
        <input id="password" type="password" autocomplete="new-password" minlength="12" maxlength="200" required bind:value={password} bind:this={field}>
        <label for="again">Password again</label>
        <input id="again" type="password" autocomplete="new-password" maxlength="200" required bind:value={again}>
        <p class="quiet">At least 12 characters. A few words in a row are fine.</p>
      {/if}
      <button class="primary" disabled={isBusy}>{way === 'code' ? invited ? 'Save and sign in' : 'Continue' : 'Open dashboard'}</button>
      {#if problem}<p class="bad" role="alert">{problem}</p>{/if}
      <div class="row">{#if way !== 'account'}<button type="button" class="small" onclick={() => choose('account')}>Sign in with an account</button>{/if}{#if way !== 'token'}<button type="button" class="small" onclick={() => choose('token')}>Use the token</button>{/if}{#if way !== 'code'}<button type="button" class="small" onclick={() => choose('code')}>I have a code</button>{/if}</div>
      {#if way === 'token'}
        <p class="quiet">Every server has a token of its own. To see it, run this on {server || 'the server'}:</p>
        <pre>sudo quibbon token</pre>
        <p class="quiet">On a Windows server it is in <code>C:\ProgramData\quibbon\data\dashboard-token</code>.</p>
      {:else if way === 'account'}<p class="quiet">Forgot the password? An administrator can give you a new code under "People".</p>{/if}
    {/if}
  </form>
</main>
