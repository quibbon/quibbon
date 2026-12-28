<script lang="ts">
  import { copy } from '../lib/act.ts';
  let { text }: { text: string } = $props();
  let line: HTMLElement, said = $state('Copy');
  async function take() {
    if (await copy(text)) said = 'Copied';
    else {
      // Some browsers do not allow it, or only on https and on this computer. The old way needs a selection.
      getSelection()?.selectAllChildren(line);
      said = document.execCommand('copy') ? 'Copied' : 'Press Ctrl+C';
    }
    setTimeout(() => { said = 'Copy'; }, 2000);
  }
</script>
<div class="command"><code bind:this={line}>{text}</code><button type="button" class="small" onclick={take}>{said}</button></div>
