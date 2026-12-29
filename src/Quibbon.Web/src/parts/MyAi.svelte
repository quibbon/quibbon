<script lang="ts">
  // For somebody of a client: how much of the AI of this month is used. How much that is, only the team knows.
  import { app } from '../lib/app.svelte.ts';
  import { day } from '../lib/text.ts';
  import Meter from './Meter.svelte';
  const ai = $derived(app.me?.ai);
</script>
{#if ai}<section class="card"><header><h2>AI for your servers</h2></header><div class="body">
  {#if ai.isNone}<p>This page gives your servers no AI. Problems are still found and shown.</p>
  {:else}<div class="measure"><span>{ai.percent}% used this month</span><Meter value={ai.percent} /></div>
    <p class="quiet">{ai.percent >= 100 ? 'Problems are still found and shown, but no AI looks at them until then.' : 'It looks into problems and answers questions.'} It starts again on {day(ai.resetsOn)}.</p>{/if}</div></section>{/if}
