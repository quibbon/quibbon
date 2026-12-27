<script lang="ts">
  import type { Kind } from '../lib/types.ts';
  import Icon from './Icon.svelte';
  let { kind = 'quiet', text }: { kind?: Kind; text: string } = $props();
</script>
<span class="chip {kind}">{#if kind === 'good'}<Icon name="check" size={13} />{:else if kind !== 'quiet'}<Icon name="alert" size={13} />{/if}{text}</span>
