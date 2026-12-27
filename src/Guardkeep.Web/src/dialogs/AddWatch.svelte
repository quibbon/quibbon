<script lang="ts">
  import { changeWatched } from '../lib/act.ts';
  import { refresh } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { plain } from '../lib/text.ts';
  import type { Watched } from '../lib/types.ts';
  import Dialog from '../parts/Dialog.svelte';
  let { server, watched, close }: { server: string; watched: Watched; close: () => void } = $props();
  let kind = $state('website'), name = $state(''), url = $state(''), contains = $state(''), service = $state(''), path = $state(''), files = $state(''), hours = $state(26), recursive = $state(false), testWith = $state(''), problem = $state('');
  // Only a database in a container shows which image the test needs. An older server cannot test at all.
  const testable = $derived((watched.kits ?? []).filter(k => k.canRestore));
  const labels: Record<string, string> = { website: 'Name on this page (optional)', container: 'Name of the container', service: 'Name of the service', backup: 'Name on this page', certificate: 'Host name, with a port if it is not 443, such as mail.example.com:993' };
  async function save() {
    const said = await changeWatched(server, changeOf());
    problem = said.isOk ? '' : said.text;
    if (problem) return;
    close();
    tell(said.text);
    refresh();
  }
  function changeOf() {
    const title = name.trim(), address = url.trim();
    if (kind === 'website') return { websites: [{ name: title || (URL.canParse(address) ? new URL(address).host : ''), url: address, contains: contains.trim(), service }] };
    if (kind === 'backup') return { backups: [{ name: title, path: path.trim(), files: files.split(',').map(f => f.trim()).filter(Boolean), maxAgeHours: hours, recursive, testWith }] };
    if (kind === 'certificate') return { certificates: [title] };
    return { services: [kind === 'container' ? `docker:${title}` : title] };
  }
</script>
<Dialog title="Watch something else" {close} {save} saveText="Try and save" busyText="Trying it…" {problem}>
  <label for="watch-kind">What is it?</label>
  <select id="watch-kind" bind:value={kind}><option value="website">A website</option><option value="service">A service</option><option value="container">A Docker container</option>{#if watched.backups}<option value="backup">A folder with backups</option>{/if}{#if watched.certificates}<option value="certificate">A certificate, for example of a mail server</option>{/if}</select>
  {#if kind === 'website'}
    <label for="watch-url">Address</label><input id="watch-url" type="url" maxlength="500" placeholder="https://www.example.com/" autocomplete="off" required bind:value={url}>
    <label for="watch-contains">Text that the page must contain (optional)</label><input id="watch-contains" maxlength="200" autocomplete="off" bind:value={contains}>
    <label for="watch-service">What serves it</label><select id="watch-service" bind:value={service}><option value="">I do not know</option>{#each watched.services as s (s.name)}<option value={s.name}>{plain(s.name)}</option>{/each}</select>
  {:else if kind === 'backup'}
    <label for="watch-path">Folder on the server</label><input id="watch-path" maxlength="300" placeholder="/home/me/backups/shop" autocomplete="off" required bind:value={path}>
    <label for="watch-files">Files, separated by commas (optional)</label><input id="watch-files" maxlength="1000" placeholder="shop-*.dump, files-*.tar.gz" autocomplete="off" bind:value={files}>
    <p class="quiet">Each pattern needs a new file by itself. Without one, any new file counts.</p>
    <label for="watch-hours">Tell me when the newest file is older than (hours)</label><input id="watch-hours" type="number" min="1" max="10000" step="any" required bind:value={hours}>
    <label class="choice"><input type="checkbox" bind:checked={recursive}><span>Also look in the folders inside it</span></label>
    {#if testable.length > 0}<label for="watch-test">Try whether the newest dump can be restored</label><select id="watch-test" bind:value={testWith}><option value="">No, only look at names, sizes and dates</option>{#each testable as k (k.name)}<option value={k.name}>Every week, with a copy of {k.name} ({k.title})</option>{/each}</select>
      <p class="quiet">It is restored into a container without network that is deleted afterwards. Your database is not touched. Every file named above must be a dump of a database.</p>{/if}
  {/if}
  <label for="watch-name">{labels[kind]}</label><input id="watch-name" autocomplete="off" required={kind !== 'website'} maxlength={kind === 'website' || kind === 'backup' ? 60 : 256} bind:value={name}>
  <p class="quiet">The server tries it first and tells you when it does not work.</p>
</Dialog>
