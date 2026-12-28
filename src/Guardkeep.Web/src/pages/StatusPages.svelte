<script lang="ts">
  import { onMount } from 'svelte';
  import { copy } from '../lib/act.ts';
  import { app, call, message, noAnswer } from '../lib/app.svelte.ts';
  import { open, tell } from '../lib/talk.svelte.ts';
  import { count } from '../lib/text.ts';
  import type { StatusPage, StatusPages } from '../lib/types.ts';
  import Icon from '../parts/Icon.svelte';
  import EditStatusPage from '../dialogs/EditStatusPage.svelte';
  let all = $state.raw<StatusPages | null>(null), problem = $state('');
  async function read() {
    const response = await call('/status').catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (response?.ok) all = await response.json();
  }
  onMount(read);
  const address = (p: StatusPage) => `${all?.address || location.origin}/status/${p.id}`;
  const edit = (page: StatusPage | null) => open(EditStatusPage, { page, choices: all!.choices, done: read });
  const take = async (p: StatusPage) => { if (await copy(address(p))) tell('The address is copied.'); else tell(`The address of the page: ${address(p)}`); };
</script>
<div class="head"><div><h1>Status pages</h1><p class="about">For customers: whether their websites work, now and in the last 30 days.</p></div>{#if app.isAdmin && all && all.choices.length > 0}<button type="button" class="primary" onclick={() => edit(null)}><Icon name="plus" />Add a page</button>{/if}</div>
<section class="card"><header><h2>Pages</h2></header><div class="body">
  {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !all}<p class="quiet" role="status">Loading…</p>{:else}
    <p class="quiet">{all.choices.length === 0 ? 'A page for customers that shows whether their websites work. It needs a watched website first.' : 'Whoever has the address of a page sees it without signing in.'}</p>
    {#if all.pages.length > 0}<ul class="items">{#each all.pages as p (p.id)}<li><div><a class="text" href={address(p)} target="_blank" rel="noopener noreferrer">{p.title}</a><p class="quiet">{count(p.sites.length, 'website')}{p.note ? ', with a note' : ''}</p></div>
      <div class="row"><button type="button" class="small" onclick={() => take(p)}>Copy address</button>{#if app.isAdmin}<button type="button" class="small" onclick={() => edit(p)}>Change</button>{/if}</div></li>{/each}</ul>
      {#if !all.address}<p class="quiet">Customers cannot reach these addresses yet. docs/install.md, "Status pages for customers", shows how to open only them to the internet.</p>{/if}{/if}{/if}</div></section>
