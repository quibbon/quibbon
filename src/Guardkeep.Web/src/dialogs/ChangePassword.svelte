<script lang="ts">
  import { app, call, message, noAnswer } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { close }: { close: () => void } = $props();
  let old = $state(''), password = $state(''), again = $state(''), problem = $state('');
  async function save() {
    if (password !== again) { problem = 'The two new passwords are not the same.'; return; }
    const response = await call('/me/password', { old, password }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    tell('The password is changed. Every other browser is signed out.');
  }
</script>
<Dialog title="Change your password" {close} {save} {problem}>
  <input type="text" autocomplete="username" value={app.me?.name} hidden>
  <label for="old">Old password</label><input id="old" type="password" autocomplete="current-password" required maxlength="200" bind:value={old}>
  <label for="new">New password</label><input id="new" type="password" autocomplete="new-password" required minlength="12" maxlength="200" bind:value={password}>
  <label for="again">New password again</label><input id="again" type="password" autocomplete="new-password" required maxlength="200" bind:value={again}>
  <p class="quiet">At least 12 characters. A few words in a row are fine.</p>
</Dialog>
