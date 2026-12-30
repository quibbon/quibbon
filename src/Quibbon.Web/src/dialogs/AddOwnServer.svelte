<script lang="ts">
  import { why } from '../lib/passkey.ts';
  import { addServer } from '../lib/team.svelte.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { close }: { close: () => void } = $props();
  let name = $state(''), problem = $state('');
  async function save() {
    problem = '';
    try { await addServer(name.trim()); } catch (e) { problem = why(e); }
  }
</script>
<Dialog title="Add a server" {close} {save} saveText="Go on" busyText="One moment…" {problem}>
  <label for="own-name">Name</label>
  <input id="own-name" bind:value={name} maxlength="41" placeholder="web1" required pattern="[a-z0-9][a-z0-9.\-]*" title="Small letters, digits, dots and dashes" autocomplete="off" autocapitalize="none" spellcheck="false">
  <p class="quiet">What you call it. Only you and your people see it.</p>
  <p>The next page is apart from this one. There you sign with your passkey and get one command for the server. It installs Quibbon, and the server then trusts you and nobody else.</p>
  <p class="quiet">Your server calls this page itself, so you open no port. Unless it has an AI of its own, parts of its logs come here when something breaks, and go to the AI from here.</p>
</Dialog>
