<script lang="ts">
  import { app, cardOf, isEntrance, isPhone, link, nameOf, product, tabs } from './lib/app.svelte.ts';
  import { talk } from './lib/talk.svelte.ts';
  import Frame from './pages/Frame.svelte';
  import Login from './pages/Login.svelte';
  import Entrance from './pages/Entrance.svelte';
  import Fleet from './pages/Fleet.svelte';
  import FleetProblems from './pages/FleetProblems.svelte';
  import StatusPages from './pages/StatusPages.svelte';
  import People from './pages/People.svelte';
  import Week from './pages/Week.svelte';
  import PhoneSettings from './pages/PhoneSettings.svelte';
  import Case from './pages/Case.svelte';
  import Server from './pages/Server.svelte';
  import Question from './parts/Question.svelte';
  import Notes from './parts/Notes.svelte';

  const names: Record<string, string> = { overview: 'Overview', problems: 'Problems', pages: 'Status pages', week: 'Weekly summary', people: 'People', settings: 'Settings' };
  const at = $derived(app.at), page = $derived(app.isFleet ? (at.tab === 'people' && !app.isAdmin ? 'Your account' : names[at.tab] ?? '') : app.title);
  const crumbs = $derived.by(() => {
    const list: { text: string; href?: string }[] = app.isFleet ? [{ text: page, href: link('fleet', at.tab) }]
      : [...(app.card?.group ? [{ text: app.card.group }] : []), { text: app.title, href: link(at.server) }, ...(at.tab === 'overview' ? [] : [{ text: tabs[at.tab as keyof typeof tabs], href: link(at.server, at.tab) }])];
    if (at.incident) list.push({ text: app.incident?.title ?? (cardOf(at.of) ? nameOf(at.of) : 'Problem') });
    return list;
  });
  const title = $derived(app.isSignedIn ? `${app.waiting > 0 ? `(${app.waiting}) ` : ''}${page} · ${product}` : product);
</script>
<svelte:head><title>{title}</title></svelte:head>
{#if app.isSignedIn === false}
  {#if isEntrance}<Entrance />{:else}<Login />{/if}
{:else if app.isSignedIn}
  <Frame {crumbs}>
    {#if at.incident}
      {#key `${at.of}/${at.incident}`}<Case />{/key}
    {:else if app.isFleet}
      {#if at.tab === 'problems'}<FleetProblems />{:else if at.tab === 'pages'}<StatusPages />{:else if at.tab === 'week'}<Week />{:else if at.tab === 'people'}<People />{:else if at.tab === 'settings' && isPhone}<PhoneSettings />{:else}<Fleet />{/if}
    {:else if app.card}
      {#key at.server}<Server card={app.card} />{/key}
    {/if}
  </Frame>
{/if}
{#if talk.dialog}{@const { part: Part, props, id } = talk.dialog}{#key id}<Part {...props} close={() => { talk.dialog = null; }} />{/key}{/if}
{#if talk.question}{#key talk.question}<Question question={talk.question} />{/key}{/if}
<Notes />
