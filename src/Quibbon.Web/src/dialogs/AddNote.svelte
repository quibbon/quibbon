<script lang="ts">
  import { call, message, noAnswer, on, refresh } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import Dialog from '../parts/Dialog.svelte';
  /** incident: the problem that the note is about. */
  let { server, incident, close }: { server: string; incident?: { id: string; title: string }; close: () => void } = $props();
  let text = $state(''), problem = $state('');
  async function save() {
    const response = await call(on(server, incident ? `/incidents/${encodeURIComponent(incident.id)}/notes` : '/notes'), { text }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    tell('The note is saved.');
    refresh();
  }
</script>
<Dialog title="Add a note for the AI" {close} {save} {problem}>
  <p>{incident ? `The AI reads it whenever this problem comes back: ${incident.title}` : 'The AI reads it before it looks at any problem of this server.'}</p>
  <label for="note-text">Note</label>
  <textarea id="note-text" rows="4" maxlength="500" required bind:value={text} placeholder="The shop is slow every Monday morning because of the newsletter. That is normal."></textarea>
  <p class="quiet">It is sent to the AI, so do not write passwords here. A note never allows an action.</p>
</Dialog>
