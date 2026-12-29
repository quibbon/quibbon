<script lang="ts">
  // One field for a question to the AI, and to go to a server or a page.
  import { Command } from 'bits-ui';
  import { onMount } from 'svelte';
  import { askAi } from '../lib/act.ts';
  import { app, clientsNow, go, isPhone, link, mayAct, nameOf, paletteText, tabs, whose } from '../lib/app.svelte.ts';
  import { health, labelOf } from '../lib/text.ts';
  import Icon, { type IconName } from '../parts/Icon.svelte';
  let { close }: { close: () => void } = $props();
  let box: HTMLDialogElement, text = $state(''), problem = $state(''), isBusy = $state(false);
  onMount(() => box.showModal());

  const has = (name: string) => name.toLowerCase().includes(text.trim().toLowerCase());
  // First about the server of this page, then about several together: those of one client, or of the team, but never of both.
  const its = $derived(app.isFleet ? undefined : app.card?.client?.id);
  const asked = $derived([
    ...(app.isFleet && app.fleet.isHub ? [] : [{ server: app.isFleet ? 'local' : app.at.server, client: '' }]),
    ...(app.fleet.isHub ? (its ? [its] : app.isFleet ? ['', ...clientsNow().map(c => c.id)] : ['']).map(client => ({ server: 'fleet', client })) : []),
  ].filter(a => mayAct(a.server)));
  const servers = $derived(app.fleet.servers.filter(s => has(labelOf(s)) || has(s.group ?? '')).slice(0, 8));
  const pages = $derived<[string, string, IconName][]>([
    ...(app.isFleet ? [] : Object.entries(tabs).filter(([id]) => id !== 'changes' || app.state?.hasTimeline).map(([id, name]) => [`${app.title}: ${name}`, link(app.at.server, id), 'right'] as [string, string, IconName])),
    ...(app.fleet.isHub ? [['Overview of all servers', link('fleet'), 'grid'], ['All problems', link('fleet', 'problems'), 'alert']] as [string, string, IconName][] : []),
    ...(isPhone || app.isClient ? [] : [['Status pages', link('fleet', 'pages'), 'globe'], ['Weekly summary', link('fleet', 'week'), 'report']] as [string, string, IconName][]),
    ...(isPhone ? [] : [[app.isAdmin ? 'People' : 'Your account', link('fleet', 'people'), 'person']] as [string, string, IconName][]),
  ].filter(([name]) => has(name as string)) as [string, string, IconName][]);

  async function question(server: string, client: string) {
    if (isBusy || text.trim() === '') return;
    isBusy = true;
    problem = await askAi(server, text.trim(), client);
    isBusy = false;
    if (!problem) box.close();
  }
  const to = (address: string) => { box.close(); go(address); };
</script>
<dialog bind:this={box} class="palette" aria-label={paletteText()} onclose={close} onclick={e => { if (e.target === box) box.close(); }}>
  <Command.Root shouldFilter={false} label="Ask or go">
    <Command.Input bind:value={text} maxlength={4000} placeholder={paletteText()} autofocus />
    {#if problem}<p class="part bad" role="alert">{problem}</p>{/if}
    <Command.List aria-label="What you can do">
      {#if text.trim() !== '' && asked.length > 0}
        <Command.Group><Command.GroupHeading>Ask the AI</Command.GroupHeading><Command.GroupItems>
          {#each asked as { server, client } (`${server} ${client}`)}<Command.Item value="ask {server} {client}" disabled={isBusy} onSelect={() => question(server, client)}><Icon name="talk" /><span class="grow">{isBusy ? 'Asking…' : text}</span><span class="quiet">about {server === 'fleet' ? whose(client) : nameOf(server)}</span></Command.Item>{/each}
        </Command.GroupItems></Command.Group>
      {:else if asked.length > 0}<p class="part quiet">Type a question, for example: {app.isFleet ? 'is anything wrong anywhere?' : 'why is the website slow?'}</p>{/if}
      {#if servers.length > 0}
        <Command.Group><Command.GroupHeading>Servers</Command.GroupHeading><Command.GroupItems>
          {#each servers as s (s.name)}<Command.Item value="server {s.name}" onSelect={() => to(link(s.name))}><i class="lamp {health(s).kind}" aria-hidden="true"></i><span class="grow">{labelOf(s)}</span><span class="quiet">{app.say(health(s, app.now).text)}</span></Command.Item>{/each}
        </Command.GroupItems></Command.Group>
      {/if}
      {#if pages.length > 0}
        <Command.Group><Command.GroupHeading>Pages</Command.GroupHeading><Command.GroupItems>
          {#each pages as [name, address, icon] (address)}<Command.Item value="page {address}" onSelect={() => to(address)}><Icon name={icon} /><span class="grow">{name}</span></Command.Item>{/each}
        </Command.GroupItems></Command.Group>
      {/if}
    </Command.List>
  </Command.Root>
</dialog>
