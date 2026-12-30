<script lang="ts">
  import type { Snippet } from 'svelte';
  import { app, call, go, home, inGroups, isEntrance, isGrouped, isPhone, link, paletteText, product, refresh, signOut, source } from '../lib/app.svelte.ts';
  import { open, talk } from '../lib/talk.svelte.ts';
  import { health, labelOf } from '../lib/text.ts';
  import Icon, { type IconName } from '../parts/Icon.svelte';
  import AddOwnServer from '../dialogs/AddOwnServer.svelte';
  import AddServer from '../dialogs/AddServer.svelte';
  import Palette from '../dialogs/Palette.svelte';
  let { crumbs, children }: { crumbs: { text: string; href?: string }[]; children: Snippet } = $props();

  const at = $derived(app.at), fleet = $derived(app.fleet);
  const places = $derived<[string, IconName, string, number][]>([...(fleet.isHub ? [['overview', 'grid', 'Overview', 0], ['problems', 'alert', 'Problems', app.waiting]] as [string, IconName, string, number][] : []),
    ...(isPhone || app.isClient ? [] : [['pages', 'globe', 'Status pages', 0], ['week', 'report', 'Weekly summary', 0]] as [string, IconName, string, number][]),
    ...(isPhone ? [] : [['people', 'person', app.isAdmin ? 'People' : 'Your account', 0]] as [string, IconName, string, number][])]);
  const version = $derived(app.version);
  const isAt = (tab: string) => app.isFleet && at.tab === tab ? 'page' : undefined;
  const isMac = /Mac|iPhone|iPad/.test(navigator.platform);

  function press(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); if (!document.querySelector('dialog[open]')) open(Palette); }
    if (e.key !== 'Escape' || e.defaultPrevented || document.querySelector('dialog[open], [role=menu]')) return;
    if (app.isMenuOpen) app.isMenuOpen = false;
    else if (at.incident) go(link(at.server, at.tab));
  }
  async function leave() { await call('/logout', {}).catch(() => null); talk.dialog = null; signOut(); }
</script>
<svelte:window onkeydown={press} onhashchange={() => { app.isMenuOpen = false; refresh(); }} />

<div class={['frame', app.isMenuOpen && 'is-open']}>
  {#if !isPhone}
    <nav class="side" aria-label="Main" id="side">
      <p class="brand"><img src="/icon.svg" alt="" width="28" height="28">{product}</p>
      {#each places as [tab, icon, name, count] (tab)}
        <a class="place" href={link('fleet', tab)} aria-current={isAt(tab)}><Icon name={icon} /><span>{name}</span>{#if count > 0}<span class="count">{count}</span>{/if}</a>
      {/each}
      {#each inGroups() as [group, servers] (group)}
        <h2>{group || (isGrouped() ? 'Other servers' : fleet.isHub ? 'Servers' : 'This server')}</h2>
        {#each servers as s (s.name)}
          <a class="place" href={link(s.name)} aria-current={at.server === s.name ? 'page' : undefined} title={app.say(health(s, app.now).text)}><i class="lamp {health(s).kind}" aria-hidden="true"></i><span>{labelOf(s)}</span>
            {#if !s.online}<small>offline</small>{/if}{#if s.waiting > 0}<span class="count">{s.waiting} <span class="unseen">{app.say('need you')}</span></span>{/if}</a>
        {/each}
      {/each}
      {#if fleet.isHub && app.isAdmin && !app.me?.isForCustomers}<button type="button" class="place quiet" onclick={() => { app.isMenuOpen = false; open(AddServer); }}><Icon name="plus" /><span>Add a server</span></button>{:else if isEntrance && app.me?.isOwner && !app.me.access?.hasEnded}<button type="button" class="place quiet" onclick={() => { app.isMenuOpen = false; open(AddOwnServer); }}><Icon name="plus" /><span>Add a server</span></button>{/if}
      <div class="foot">{#if app.me?.hasAccount}<span>Signed in as {app.me.name}{app.me.client ? `, ${app.me.client}` : ''}</span>{/if}<div><span>{#if version}Version {version}{/if}</span><button type="button" onclick={leave}>Sign out</button></div><a href={source} target="_blank" rel="noopener noreferrer">Source code, AGPL-3.0</a></div>
    </nav>
    <button type="button" class="shade" aria-label="Close the menu" tabindex="-1" onclick={() => { app.isMenuOpen = false; }}></button>
  {/if}
  <div class="main">
    <header class="bar">
      {#if isPhone}
        {#if at.incident || (!app.isFleet && fleet.isHub)}<a class="button bare menu" aria-label="Back" href={at.incident ? link(at.server, at.tab) : home()}><span class="turned"><Icon name="right" size={22} /></span></a><nav class="crumbs" aria-label="Where you are"><span aria-current="page">{crumbs.at(-1)?.text}</span></nav>
        {:else}<p class="brand"><img src="/icon.svg" alt="" width="28" height="28">{product}</p>{/if}
      {:else}
        <button type="button" class="bare menu" aria-label="Menu" aria-controls="side" aria-expanded={app.isMenuOpen} onclick={() => { app.isMenuOpen = true; }}><Icon name="menu" size={20} /></button>
        <nav class="crumbs" aria-label="Where you are">
          {#each crumbs as c, i (i)}{#if i > 0}<Icon name="right" size={14} />{/if}{#if i === crumbs.length - 1}<span aria-current="page">{c.text}</span>{:else if c.href}<a href={c.href}>{c.text}</a>{:else}<span>{c.text}</span>{/if}{/each}
        </nav>
        <button type="button" class="find" onclick={() => open(Palette)} aria-label={paletteText()}><Icon name="search" /><span>{paletteText()}</span><kbd>{isMac ? '⌘' : 'Ctrl'} K</kbd></button>
      {/if}
    </header>
    {#if app.isOffline}<p class="notice wrong" role="alert"><Icon name="alert" />No connection to {product}. The values below are old. Trying again…</p>{/if}
    {#if app.state?.helperProblem}<p class="notice wrong" role="alert"><Icon name="alert" />{app.state.helperProblem} Checks and actions do not work until this is solved.</p>{/if}
    {#if app.state?.isBlockingBroken}<p class="notice wrong" role="alert"><Icon name="alert" />{app.state.blockingProblem}</p>{/if}
    {#if app.state?.updateNotice}<p class="notice"><Icon name="update" />{app.state.updateNotice}</p>{/if}
    <main class="page">{@render children()}</main>
  </div>
  {#if isPhone}
    <nav class="below" aria-label="Main">
      <a href={home()} aria-current={!at.incident && (app.isFleet ? at.tab === 'overview' : at.tab !== 'problems') ? 'page' : undefined}><Icon name="grid" size={21} />{fleet.isHub ? 'Servers' : 'Server'}</a>
      <a href={link(fleet.isHub ? 'fleet' : 'local', 'problems')} aria-current={at.incident || at.tab === 'problems' ? 'page' : undefined}><Icon name="alert" size={21} />Problems{#if app.waiting > 0}<span class="count">{app.waiting}</span>{/if}</a>
      <button type="button" onclick={() => open(Palette)}><Icon name="search" size={21} />{app.mayAct ? 'Ask' : 'Find'}</button>
      <a href="#fleet/settings" aria-current={isAt('settings')}><Icon name="gear" size={21} />Settings</a>
    </nav>
  {/if}
</div>
