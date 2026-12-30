<script lang="ts">
  import { removeServer } from '../lib/act.ts';
  import { app, isPhone, link, tabs, type Tab } from '../lib/app.svelte.ts';
  import { health, since } from '../lib/text.ts';
  import type { Card } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  import Icon from '../parts/Icon.svelte';
  import Menu from '../parts/Menu.svelte';
  import Overview from './Overview.svelte';
  import Problems from './Problems.svelte';
  import Changes from './Changes.svelte';
  import Tasks from './Tasks.svelte';
  import Watched from './Watched.svelte';
  import Messages from './Messages.svelte';
  import Safety from './Safety.svelte';
  let { card }: { card: Card } = $props();

  const pages = { overview: Overview, problems: Problems, changes: Changes, tasks: Tasks, watched: Watched, messages: Messages, safety: Safety };
  const at = $derived(app.at.tab as Tab), Page = $derived(pages[at]);
  const shown = $derived((Object.keys(tabs) as Tab[]).filter(id => id !== 'changes' || app.state?.hasTimeline));
  // Those that have no place on a narrow screen are in a menu, so that none is cut off.
  const main = ['overview', 'problems', 'changes'], rest = $derived(shown.filter(id => !main.includes(id)));
  const about = $derived([card.name === 'local' && app.fleet.isHub ? 'Hub' : null, card.os || card.system, card.upSince ? `started ${since(card.upSince, app.now)}` : null, app.state?.llm ? `AI: ${app.state.llm}` : null,
    !app.isClient && card.version && card.version !== app.version ? `version ${card.version}, the hub has ${app.version}` : null].filter(Boolean));
  const state = $derived(health(card, app.now));
</script>
<div class="head">
  <div><h1>{app.title}</h1><div class="about"><Chip kind={state.kind} text={app.say(state.text).charAt(0).toUpperCase() + app.say(state.text).slice(1)} />{#if app.state?.dryRun}<Chip kind="warn" text="Dry run: nothing is changed" />{/if}<span>{about.join(' · ')}</span></div></div>
  {#if card.name === 'local' && app.fleet.terminal}<a class="button" href="/terminal" target="_blank" rel="noopener"><Icon name="terminal" />Terminal</a>{/if}
</div>
{#if card.isClosed}{:else if card.signs}<p class="quiet">Every change on this server needs the passkey of somebody whom it knows itself. {app.isClient ? 'Nobody else can approve anything here, also not the people who run this page.' : 'You can look, and the people of the client decide.'}</p>{:else if !card.managed}<p class="quiet">The hub may look at this server but not act. To change that, run on the server the command with which it joined the hub again, with <code>{card.system === 'Windows' ? '-Manage' : '--manage'}</code> at the end. Nothing has to be added here again.</p>{/if}
{#if card.isClosed}
  <section class="card"><header><h2>Only {card.client?.name ?? 'its customer'} sees into this server</h2></header><div class="body"><p>An owner there can let your team look for some days, under "People". You can never change anything on it from here.</p></div></section>
{:else if app.state === null}
  <section class="card"><header><h2>No connection to this server</h2></header><div class="body"><p>{card.problem || 'It appears here again as soon as it is connected.'}</p>
    {#if !isPhone && app.isAdmin && card.name !== 'local'}<div class="row"><Act kind="" run={() => removeServer(card.name)}>Remove from the hub</Act></div>{/if}</div></section>
{:else}
  <nav class="tabs" aria-label="Parts of this server">
    {#each shown as id (id)}<a href={link(card.name, id)} class={main.includes(id) ? '' : 'rest'} aria-current={id === at ? 'page' : undefined}>{tabs[id]}{#if id === 'problems' && card.waiting > 0}<span class="count">{card.waiting}</span>{/if}</a>{/each}
    <Menu kind="more" label="More parts of this server" text={rest.includes(at) ? tabs[at] : 'More'} isCurrent={rest.includes(at)} items={rest.map(id => ({ text: tabs[id], href: link(card.name, id) }))} />
  </nav>
  <Page {card} state={app.state} />
{/if}
