<script lang="ts">
  import { fileName } from '../lib/act.ts';
  import { call, message, noAnswer, on, product, refresh, signs } from '../lib/app.svelte.ts';
  import { ask } from '../lib/talk.svelte.ts';
  import { count } from '../lib/text.ts';
  import type { Card } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { card, done, close }: { card: Card; done: () => void; close: () => void } = $props();
  let said = $state(''), problem = $state(''), files = $state<FileList>(), replace = $state(false), kind = $state('lessons'), days = $state<number | null>(null), words = $state('');

  /** @returns The answer, or null after the reason was shown. */
  async function send(path: string, text: string): Promise<any> {
    said = problem = '';
    const response = await call(on(card.name, `/memory/${path}`), { text }).catch(() => null);
    if (response?.ok) return response.json();
    problem = response ? await message(response) : noAnswer;
    return null;
  }
  async function save() {
    const file = await send('export', '');
    if (!file) return;
    const url = URL.createObjectURL(new Blob([JSON.stringify(file, null, 2)], { type: 'application/json' })), a = document.createElement('a');
    a.href = url;
    a.download = `quibbon-memory-${fileName(card.name)}-${file.at.slice(0, 10)}.json`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
    said = `Exported ${count(file.notes.length, 'note')} and ${count(file.lessons.length, 'problem')}.`;
  }
  async function load() {
    said = problem = '';
    const file = files?.[0];
    if (!file) { problem = 'Choose a file first.'; return; }
    if (replace && !await ask('Delete the memory first?', 'Everything that is remembered now is deleted first. Export it before if you may want it back.', 'Delete and import', true)) return;
    const answer = await send(replace ? 'import/replace' : 'import', await file.text());
    if (!answer) return;
    said = `Imported ${count(answer.notes, 'note')} and ${count(answer.lessons, 'problem')}.${answer.skipped > 0 ? ` ${answer.skipped} skipped, because they were here already or are never remembered.` : ''}`;
    changed();
  }
  async function clean() {
    const filter = JSON.stringify({ kind, text: words.trim(), before: days == null ? null : new Date(Date.now() - days * 864e5).toISOString() });
    const found = await send('count', filter);
    if (!found) return;
    if (found.notes + found.lessons === 0) { said = 'Nothing matches.'; return; }
    const what = `${count(found.notes, 'note')} and what helped against ${count(found.lessons, 'problem')}`;
    if (!await ask('Clean up the memory?', `This deletes ${what}. It cannot be undone. An export would keep a copy.`, 'Delete', true)) return;
    if (await send('clean', filter)) said = `Deleted ${what}.`;
    changed();
  }
  function changed() { done(); refresh(); }
</script>
<Dialog title="What {product} remembers" {close} cancelText="Close" {problem}>
  <fieldset><legend>Export</legend><p class="quiet">Saves the notes and what helped as a JSON file, as a copy or for another server. It may contain names and paths of this server.</p><Act kind="" run={save}>Export</Act></fieldset>
  <!-- Nobody can read a whole file before signing it. -->
  {#if !signs(card.name)}<fieldset><legend>Import</legend><input type="file" accept=".json,application/json" aria-label="File" bind:files>
    <label class="choice"><input type="checkbox" bind:checked={replace}><span>Delete what is remembered now first</span></label>
    <p class="quiet">Import only files that you trust: the AI reads them. An action from a file always asks you.</p><Act kind="" run={load}>Import</Act></fieldset>{/if}
  <fieldset><legend>Clean up</legend><select aria-label="What" bind:value={kind}><option value="lessons">What helped against problems</option><option value="notes">Notes</option><option value="">Both</option></select>
    <label for="memory-days">Not seen for so many days (optional)</label><input id="memory-days" type="number" min="0" max="36500" bind:value={days}>
    <label for="memory-text">With these words (optional)</label><input id="memory-text" maxlength="200" autocomplete="off" bind:value={words}>
    <p class="quiet">You see how much it is before anything is deleted.</p><Act kind="" run={clean}>Clean up</Act></fieldset>
  {#if said}<p class="good" role="status">{said}</p>{/if}
</Dialog>
