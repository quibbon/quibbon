<script lang="ts">
  import { onMount } from 'svelte';
  import { call, message, noAnswer, on, refresh } from '../lib/app.svelte.ts';
  import type { Job } from '../lib/types.ts';
  import Command from '../parts/Command.svelte';
  import Dialog from '../parts/Dialog.svelte';
  /** job: null for a new one. */
  let { server, job, close }: { server: string; job: Job | null; close: () => void } = $props();
  interface How { id: string; name: string; command: string; example: string }
  // svelte-ignore state_referenced_locally
  const start = job, unitOf = (m: number) => m % 1440 === 0 ? 1440 : m % 60 === 0 ? 60 : 1, first = start?.everyMinutes ?? 1440, second = start?.lateMinutes ?? 60;
  let id = $state(start?.id ?? ''), title = $state(start ? 'Change the job' : 'Expect a job'), name = $state(start?.name ?? ''), problem = $state(''), how = $state.raw<How | null>(null);
  let every = $state(first / unitOf(first)), everyUnit = $state(unitOf(first)), late = $state(second / unitOf(second)), lateUnit = $state(unitOf(second));
  onMount(async () => {
    const response = start ? await call(on(server, `/jobs/${start.id}/show`), {}).catch(() => null) : null;
    if (response?.ok) how = await response.json();
  });
  async function save() {
    const response = await call(on(server, '/jobs'), { text: JSON.stringify({ id, name, everyMinutes: every * everyUnit, lateMinutes: late * lateUnit }) }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (!response?.ok) return;
    refresh();
    if (id) return close();
    // A new one still has to be told where to call.
    how = await response.json();
    id = how!.id;
    title = `Now let "${how!.name}" report`;
  }
</script>
<Dialog {title} {close} {save} {problem} cancelText="Close">
  <p class="quiet">This starts nothing. Describe a job that already runs on the server by itself. After you save, you get one line to add to it, with which it reports in here.</p>
  <label for="job-name">Name</label><input id="job-name" maxlength="60" required autocomplete="off" placeholder="Nightly import" bind:value={name}>
  <label for="job-every">The job runs every</label><div class="row"><input id="job-every" class="short" type="number" min="1" max="10000" required bind:value={every}><select class="short" aria-label="Unit" bind:value={everyUnit}><option value={1}>minutes</option><option value={60}>hours</option><option value={1440}>days</option></select></div>
  <label for="job-late">Tell me when its report is late by more than</label><div class="row"><input id="job-late" class="short" type="number" min="1" max="10000" required bind:value={late}><select class="short" aria-label="Unit" bind:value={lateUnit}><option value={1}>minutes</option><option value={60}>hours</option><option value={1440}>days</option></select></div>
  <p class="quiet">Allow for the time that the job itself needs. Where it only runs on weekdays, allow for the weekend.</p>
  {#if how}<p><b>Now add this to the job</b>, right after its program, on this server. Until then, nothing reports in. It says when the job was done, and whether it ended well:</p><Command text={how.command} />
    <p class="quiet">For example:</p><pre>{how.example}</pre><p class="quiet">The address is secret: whoever knows it can say that the job ran. It works only on the server itself.</p>{/if}
</Dialog>
