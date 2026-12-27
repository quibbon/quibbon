<script lang="ts">
  // A button that waits until what it started is done.
  import type { Snippet } from 'svelte';
  let { run, kind = 'small', busy, disabled = false, children }: { run: () => unknown; kind?: string; busy?: string; disabled?: boolean; children: Snippet } = $props();
  let isBusy = $state(false);
  async function start() {
    isBusy = true;
    try { await run(); } finally { isBusy = false; }
  }
</script>
<button type="button" class={kind} disabled={disabled || isBusy} onclick={start}>{#if isBusy && busy}{busy}{:else}{@render children()}{/if}</button>
