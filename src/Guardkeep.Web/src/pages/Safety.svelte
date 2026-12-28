<script lang="ts">
  import { act, removeServer } from '../lib/act.ts';
  import { app, isPhone, link, mayChange, mayManage, product } from '../lib/app.svelte.ts';
  import { ask } from '../lib/talk.svelte.ts';
  import { labelOf, time } from '../lib/text.ts';
  import type { Card, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  import Icon from '../parts/Icon.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const may = $derived(mayChange(card)), changes = $derived(state.changes ?? []), isOn = $derived(state.blocksByItself), isPossible = $derived(!state.blockingProblem && !state.dryRun);
  // Off until somebody switches it on, because it is the one thing that happens without a person.
  async function switchBlocking() {
    if (isOn || await ask('Block clear attackers without asking you?', `On ${labelOf(card)}, each is blocked for 24 hours. That is who fails 20 logins in a day, or tries at least 5 known weak spots of websites and gets none. You can unblock each here.`, 'Switch it on'))
      await act(card.name, '/auto-block', isOn ? 'off' : 'on');
  }
</script>
{#if state.watched?.attacks?.isOn === false}<p class="notice inside"><Icon name="alert" /><span>{product} does not look for attacks on this server. <a href={link(card.name, 'watched')}>Switch it on under "Watched"</a></span></p>{/if}
<section class="card"><header><h2>Blocked addresses</h2></header><div class="body">
  {#if state.blockingProblem && !state.isBlockingBroken}<p class="warn">{state.blockingProblem}</p>{/if}
  {#if state.blocks.length === 0}<p class="quiet">{product} blocks no address at the moment.</p>{:else}<ul class="items">{#each state.blocks as b (b.address)}<li><span><b>{b.address}</b> <span class="quiet">until {time(b.until)}</span></span>{#if may}<Act run={() => act(card.name, `/blocks/${encodeURIComponent(b.address)}/remove`)}>Unblock</Act>{/if}</li>{/each}</ul>{/if}
  {#if isOn != null}<div><label class="choice"><input type="checkbox" role="switch" checked={isOn} disabled={!mayManage(card) || (!isOn && !isPossible)} onclick={e => { e.preventDefault(); switchBlocking(); }}><span>Block clear attackers for 24 hours without asking</span></label>
    <p class="quiet">Never an address that signed in lately, one of Cloudflare, or one in <code>harness.firewall.neverBlock</code>. Put your own address there if it does not change. Ranges and everything less clear still wait for you.</p></div>{/if}</div></section>
{#if changes.length > 0}<section class="card"><header><h2>What you can take back</h2></header><div class="body"><ul class="items">{#each changes as c (c.id)}<li><span>{c.title} <span class="quiet">since {time(c.at)}</span></span>{#if may}<Act run={() => act(card.name, `/changes/${encodeURIComponent(c.id)}/undo`)}>Undo</Act>{/if}</li>{/each}</ul></div></section>{/if}
<section class="card"><header><h2>What {product} may do here</h2></header><div class="body"><p class="quiet">The AI can only propose these actions. The settings file decides which of them run without asking.</p>
  <ul class="items">{#each state.actions as a (a.name)}<li><div><code>{a.name}</code><p class="quiet">{a.description}</p></div><Chip kind={a.mode === 'auto' ? 'warn' : 'quiet'} text={a.mode === 'auto' ? 'Runs by itself' : 'Asks first'} /></li>{/each}</ul></div></section>
{#if card.name !== 'local' && !isPhone && app.isAdmin}<section class="card"><header><h2>Connection to the hub</h2></header><div class="body"><p class="quiet">After you remove it, this hub no longer watches the server.</p><div class="row"><Act kind="" run={() => removeServer(card.name)}>Remove from the hub</Act></div></div></section>{/if}
