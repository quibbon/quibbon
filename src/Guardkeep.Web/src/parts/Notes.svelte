<script lang="ts">
  import { forget, talk } from '../lib/talk.svelte.ts';
  import Icon from './Icon.svelte';
  // An open dialog lies above everything else on the page. What is said meanwhile has to be above it too.
  let box: HTMLElement;
  $effect(() => { if (talk.notes.length > 0) { box.hidePopover(); box.showPopover(); } else box.hidePopover(); });
</script>
<div bind:this={box} class="notes" popover="manual" role="status">
  {#each talk.notes as n (n.id)}<div><Icon name={n.isBad ? 'alert' : 'check'} kind={n.isBad ? 'bad' : 'good'} /><span class="grow">{n.text}</span><button type="button" class="bare" aria-label="Close" onclick={() => forget(n.id)}><Icon name="cross" /></button></div>{/each}
</div>
