<script lang="ts">
  import { app, call, cardOf, message, nameOf, noAnswer } from '../lib/app.svelte.ts';
  import { ask } from '../lib/talk.svelte.ts';
  import type { StatusPage } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  /** page: null for a new one. */
  let { page, choices, done, close }: { page: StatusPage | null; choices: { server: string; site: string }[]; done: () => void; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  const start = page, chosen = start?.sites ?? [];
  // One that is gone from its server can stay on the page.
  // svelte-ignore state_referenced_locally
  const all = [...choices, ...chosen.filter(s => !choices.some(c => c.server === s.server && c.site === s.site))];
  let title = $state(start?.title ?? ''), note = $state(start?.note ?? ''), problem = $state('');
  let sites = $state(all.map(c => { const s = chosen.find(o => o.server === c.server && o.site === c.site); return { server: c.server, site: c.site, isOn: !!s, label: s?.label ?? c.site }; }));
  async function send(path: string, body: object) {
    const response = await call(path, body).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    done();
  }
  const save = () => send(start ? `/status/${start.id}` : '/status', { title, note, sites: sites.filter(s => s.isOn).map(({ server, site, label }) => ({ server, site, label })) });
  const remove = async () => { if (await ask('Remove this page?', 'Its address stops working for good, and its measurements are deleted.', 'Remove', true)) await send(`/status/${start!.id}/remove`, {}); };
</script>
{#snippet extra()}<Act kind="" run={remove}>Remove</Act>{/snippet}
<Dialog title={start ? 'Change the status page' : 'Add a status page'} {close} {save} {problem} extra={start ? extra : undefined}>
  <label for="page-title">Title</label><input id="page-title" maxlength="80" required autocomplete="off" placeholder="Status of the Miller shop" bind:value={title}>
  <label for="page-note">Note for the visitors (optional)</label><textarea id="page-note" rows="3" maxlength="1000" bind:value={note} placeholder="On Sunday from 20:00 to 21:00 we work on the server. The shop may be away for some minutes."></textarea>
  <fieldset><legend>Websites, and the names that visitors read</legend>{#each sites as s (`${s.server}/${s.site}`)}<div class="two"><label class="choice"><input type="checkbox" bind:checked={s.isOn}><span>{s.site}{#if app.fleet.isHub}{' '}<span class="quiet">{nameOf(s.server)}{cardOf(s.server)?.group ? `, ${cardOf(s.server)?.group}` : ''}</span>{/if}</span></label>
    <input maxlength="80" autocomplete="off" aria-label="Name of {s.site} for visitors" bind:value={s.label}></div>{/each}</fieldset>
  <p class="quiet">Visitors do not see the names of the servers, the addresses of the websites, or why something failed.</p>
</Dialog>
