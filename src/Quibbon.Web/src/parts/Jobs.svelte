<script lang="ts">
  import { act } from '../lib/act.ts';
  import { app, product } from '../lib/app.svelte.ts';
  import { ask, open } from '../lib/talk.svelte.ts';
  import { since, times } from '../lib/text.ts';
  import type { Card, Job, Kind, Watched } from '../lib/types.ts';
  import EditJob from '../dialogs/EditJob.svelte';
  import Chip from './Chip.svelte';
  import Menu from './Menu.svelte';
  let { card, w, may }: { card: Card; w: Watched; may: boolean } = $props();
  const status = (j: Job): [Kind, string] => j.isLate ? ['bad', j.lastAt ? `Late, last report ${since(j.lastAt, app.now)}` : 'Did not report'] : j.hasFailed ? ['bad', `Ended with ${j.lastCode} ${since(j.lastAt!, app.now)}`] : j.lastAt ? ['good', `Reported ${since(j.lastAt, app.now)}`] : ['quiet', 'No report yet'];
  const remove = async (j: Job) => { if (await ask('Stop waiting for this job?', `${j.name}: take the call out of the job too.`, 'Remove', true)) await act(card.name, `/jobs/${j.id}/remove`); };
</script>
{#if w.jobs}
  <section class="card"><header><h2>Jobs that report in</h2>{#if may}<button type="button" class="small" onclick={() => open(EditJob, { server: card.name, job: null })}>Expect a job</button>{/if}</header><div class="body">
    <p class="quiet">{product} starts none of these. They are jobs that already run on this server by themselves, such as a nightly import in the crontab. Each calls {product} when it is done, and you hear when one failed or did not call in time.</p>
    {#if w.jobs.length === 0}<p class="quiet">None yet. "Expect a job" gives you one line to add to the job.</p>{:else}<ul class="items">{#each w.jobs as j (j.id)}<li><span><b>{j.name}</b> <span class="quiet">· every {times(j.everyMinutes).replace(/^1 /, '')}, at most {times(j.lateMinutes)} late</span></span>
      <div class="row"><Chip kind={status(j)[0]} text={status(j)[1]} />{#if may}<Menu label="More for {j.name}" items={[{ text: 'Change', run: () => open(EditJob, { server: card.name, job: j }) }, { text: 'Remove', run: () => remove(j), isDangerous: true }]} />{/if}</div></li>{/each}</ul>{/if}</div></section>
{/if}
