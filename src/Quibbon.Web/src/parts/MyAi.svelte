<script lang="ts">
  // For somebody of a client: whose AI looks at their servers, and how much of it is used this month. How much that is, only the team knows.
  import { app, isEntrance, refresh } from '../lib/app.svelte.ts';
  import { removeAiKey, setAiKey } from '../lib/entrance.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { day } from '../lib/text.ts';
  import SetAiKey from '../dialogs/SetAiKey.svelte';
  import Act from './Act.svelte';
  import Meter from './Meter.svelte';
  const ai = $derived(app.me?.ai), key = $derived(app.me?.aiKey);
  const set = () => open(SetAiKey, { whose: 'your servers', withPasskey: true, keep: async (value: string) => { await setAiKey(value); await refresh(); } });
  async function remove() {
    if (!await ask('Remove your AI key?', 'Your servers use the AI of this page again, as far as there is some for you. You confirm with your passkey.', 'Remove', true)) return;
    try { await removeAiKey(); } catch (e) { tell(why(e), true); }
    await refresh();
  }
</script>
{#if key || (!app.me?.access?.hasEnded && (ai || isEntrance))}<section class="card"><header><h2>AI for your servers</h2></header><div class="body">
  {#if key}<p>Your servers use your own key of Anthropic, which ends with <b>{key.lastFour}</b>.</p>
    {#if key.problem}<p class="bad">It did not work the last time, so no AI looks at your problems. {key.problem}</p>{/if}
  {:else if !ai}<p class="quiet">The AI of this page looks into the problems of your servers.</p>
  {:else if ai.isNone}<p>This page gives your servers no AI. Problems are still found and shown.</p>
  {:else}<div class="measure"><span>{ai.percent}% used this month</span><Meter value={ai.percent} /></div>
    <p class="quiet">{ai.percent >= 100 ? 'Problems are still found and shown, but no AI looks at them until then.' : 'It looks into the problems of your servers.'} It starts again on {day(ai.resetsOn)}.</p>{/if}
  {#if isEntrance}<div class="row"><button type="button" onclick={set} disabled={app.me?.access?.hasEnded}>{key ? 'Set another key' : 'Use your own AI key'}</button>{#if key}<Act kind="" run={remove}>Remove the key</Act>{/if}</div>{/if}</div></section>{/if}
