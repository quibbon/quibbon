<script lang="ts">
  import { act } from '../lib/act.ts';
  import { mayManage } from '../lib/app.svelte.ts';
  import type { Card, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const may = $derived(mayManage(card)), alerts = $derived(state.alerts);
</script>
{#if !alerts}<p class="quiet">Update this server to switch its messages on and off here.</p>{:else}
  <section class="card"><header><h2>Send messages about</h2></header><div class="body">
    <p class="quiet">{alerts.alertsItself ? 'What is switched off still appears here, but sends no message.' : 'This server has no Telegram, e-mail or webhook of its own. The switches count for messages of its hub.'}</p>
    <ul class="items">{#each alerts.topics as t (t.id)}<li><label class="choice"><input type="checkbox" role="switch" checked={t.isOn} disabled={!may} onclick={e => { e.preventDefault(); act(card.name, `/alerts/${t.id}`, t.isOn ? 'off' : 'on'); }}><span>{t.title}</span></label></li>{/each}</ul>
    <p class="quiet">Attacks come as one summary in the morning, and you always hear at once when somebody signs in after an attack.</p></div></section>
  {#if alerts.problems.length > 0}<section class="card"><header><h2>Single problems without messages</h2></header><div class="body"><ul class="items">{#each alerts.problems as p (p.id)}<li><span>{p.title}</span>{#if may}<Act run={() => act(card.name, `/alerts/${encodeURIComponent(p.id)}`, 'on')}>Switch on</Act>{/if}</li>{/each}</ul></div></section>{/if}
{/if}
