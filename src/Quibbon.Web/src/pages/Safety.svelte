<script lang="ts">
  import { act, removeServer } from '../lib/act.ts';
  import { app, isPhone, link, mayChange, mayManage, product, signs } from '../lib/app.svelte.ts';
  import { ask } from '../lib/talk.svelte.ts';
  import { labelOf, time } from '../lib/text.ts';
  import type { Card, Choice, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  import Hardening from '../parts/Hardening.svelte';
  import Icon from '../parts/Icon.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const may = $derived(mayChange(card)), changes = $derived(state.changes ?? []), isOn = $derived(state.blocksByItself), isPossible = $derived(!state.blockingProblem && !state.dryRun);
  // An older server does not send the choices, and an older hub knows nothing of them.
  const actions = $derived<Choice[]>(state.choices ?? state.actions);
  const words = (mode: string, always = false) => mode === 'auto' ? 'Runs by itself' : mode === 'off' ? 'Switched off' : always ? 'Always asks first' : 'Asks first';
  async function choose(a: Choice, mode: string) {
    if (mode !== 'auto' || await ask(`Let ${a.name} run without asking you?`, `${a.description} On ${labelOf(card)}, it then runs as soon as the AI proposes it for a problem. The AI can be wrong, and text in your logs can mislead it. What was added on the dashboard to be watched still asks first.`, 'Let it run'))
      await act(card.name, `/actions/${encodeURIComponent(a.name)}/mode`, mode);
  }
  const switchRules = () => act(card.name, '/rules-first', state.rulesFirst ? 'off' : 'on');
  const switchWebsites = () => act(card.name, '/website-rules', state.websiteRules ? 'off' : 'on');
  // Off until somebody switches it on, because it happens without a person.
  async function switchBlocking() {
    if (isOn || await ask('Block clear attackers without asking you?', `On ${labelOf(card)}, each is blocked for 24 hours. That is who fails 20 logins in a day, or tries at least 5 known weak spots of websites, or 2 that only attackers know, and gets none. You can unblock each here.`, 'Switch it on'))
      await act(card.name, '/auto-block', isOn ? 'off' : 'on');
  }
</script>
{#if state.watched?.attacks?.isOn === false}<p class="notice inside"><Icon name="alert" /><span>{product} does not look for attacks on this server. <a href={link(card.name, 'watched')}>Switch it on under "Watched"</a></span></p>{/if}
<Hardening {card} {state} />
<section class="card"><header><h2>Blocked addresses</h2></header><div class="body">
  {#if state.blockingProblem && !state.isBlockingBroken}<p class="warn">{state.blockingProblem}</p>{/if}
  {#if state.blocks.length === 0}<p class="quiet">{product} blocks no address at the moment.</p>{:else}<ul class="items">{#each state.blocks as b (b.address)}<li><span><b>{b.address}</b> <span class="quiet">until {time(b.until)}</span></span>{#if may}<Act run={() => act(card.name, `/blocks/${encodeURIComponent(b.address)}/remove`)}>Unblock</Act>{/if}</li>{/each}</ul>{/if}
</div></section>
{#if changes.length > 0}<section class="card"><header><h2>What you can take back</h2></header><div class="body"><ul class="items">{#each changes as c (c.id)}<li><span>{c.title} <span class="quiet">since {time(c.at)}</span></span>{#if may}<Act run={() => act(card.name, `/changes/${encodeURIComponent(c.id)}/undo`)}>Undo</Act>{/if}</li>{/each}</ul></div></section>{/if}
<section class="card"><header><h2>What {product} may do here</h2></header><div class="body"><p class="quiet">The AI can only propose these actions. {!state.choices ? 'The settings file decides which of them run without asking.' : mayManage(card) ? 'Choose which of them wait for your approval.' : signs(card.name) ? 'An owner of this server chooses which of them wait for approval.' : 'An administrator chooses which of them wait for approval.'}</p>
  <ul class="items">{#each actions as a (a.name)}<li><div><code>{a.name}</code><p class="quiet">{a.description}</p></div>
    {#if state.choices && mayManage(card) && !a.isFixed}<select class="mode" aria-label="What {a.name} may do" value={a.mode} onchange={e => { const mode = e.currentTarget.value; e.currentTarget.value = a.mode; choose(a, mode); }}><option value="ask">{words('ask', a.alwaysAsks)}</option>{#if !a.alwaysAsks}<option value="auto">{words('auto')}</option>{/if}<option value="off">{words('off')}</option></select>
    {:else}<Chip kind={a.mode === 'auto' ? 'warn' : 'quiet'} text={words(a.mode, a.alwaysAsks)} />{/if}
    {#if a.name === 'block_address' && isOn != null}<div class="exception"><label class="choice"><input type="checkbox" role="switch" checked={isOn && a.mode !== 'off'} disabled={a.mode === 'off' || !mayManage(card) || (!isOn && !isPossible)} onclick={e => { e.preventDefault(); switchBlocking(); }}><span>{a.mode === 'ask' ? 'Except clear attackers: block them' : 'Block clear attackers'} for 24 hours without asking</span></label>
      <p class="quiet">Clear is who fails 20 logins in a day, or tries at least 5 known weak spots of websites, or 2 that only attackers know, and gets none. A fixed rule decides this, not the AI. It never blocks an address that signed in lately, one of Cloudflare, or one in <code>harness.firewall.neverBlock</code>. Put your own address there if it does not change.</p></div>{/if}</li>{/each}</ul></div></section>
{#if state.rulesFirst != null}<section class="card"><header><h2>Attacks and the AI</h2></header><div class="body">
  <label class="choice"><input type="checkbox" role="switch" checked={state.rulesFirst} disabled={!mayManage(card)} onclick={e => { e.preventDefault(); switchRules(); }}><span>Explain known attacks without the AI</span></label>
  <p class="quiet">Known is who got nothing: every login failed, and so did every suspicious request to a website. Fixed rules explain such an attack and suggest whom to block. The AI still looks at everything else, and at every attack while a website, the CPU or the memory has a problem.</p></div></section>{/if}
{#if state.websiteRules != null}<section class="card"><header><h2>Websites and the AI</h2></header><div class="body">
  <label class="choice"><input type="checkbox" role="switch" checked={state.websiteRules} disabled={!mayManage(card)} onclick={e => { e.preventDefault(); switchWebsites(); }}><span>Explain websites that are down without the AI when the cause is clear</span></label>
  <p class="quiet">Fixed rules recognise a website that is hosted elsewhere, a name that cannot be found, a wrong or expired certificate, and a service that has stopped. Otherwise the AI looks if the website is still down after 5 minutes, or after 30 minutes if it explained the same outage in the last 7 days. It does not wait where an action may run without asking. You get the message as early as before.</p></div></section>{/if}
{#if card.name !== 'local' && !isPhone && app.isAdmin}<section class="card"><header><h2>Connection to the hub</h2></header><div class="body"><p class="quiet">After you remove it, this hub no longer watches the server.</p><div class="row"><Act kind="" run={() => removeServer(card.name)}>Remove from the hub</Act></div></div></section>{/if}
