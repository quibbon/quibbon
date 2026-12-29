<script lang="ts">
  // For somebody of a client whose access has a last day, such as of a trial.
  import { app } from '../lib/app.svelte.ts';
  import { day } from '../lib/text.ts';
  const access = $derived(app.me?.access), whom = $derived(access?.ask || 'the people who look after your servers');
</script>
{#if access}<section class="card"><header><h2>Your access</h2></header><div class="body">
  {#if access.hasEnded}<p><b>Your access has ended.</b> The last day was {day(access.lastDay)}.</p>
    <p class="quiet">Your servers go on watching themselves, and nothing was deleted. This page does not show them any more, and you get no alerts. If you want to go on, ask {whom}. Then everything is back at once.</p>
  {:else}<p>Your access lasts until {day(access.lastDay)}.</p><p class="quiet">If you want to keep it, ask {whom}.</p>{/if}</div></section>{/if}
