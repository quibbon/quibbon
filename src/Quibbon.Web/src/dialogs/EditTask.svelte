<script lang="ts">
  import { call, message, noAnswer, on, product, refresh } from '../lib/app.svelte.ts';
  import type { Automation } from '../lib/types.ts';
  import Dialog from '../parts/Dialog.svelte';
  /** task: null for a new one. */
  let { server, task, zone, readable, aiProblem, close }: { server: string; task: Automation | null; zone: string; readable?: { logs: string[]; services: string[] }; aiProblem?: string; close: () => void } = $props();
  const week = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
  // The dialog keeps what it was opened with, also when the page behind it gets news.
  // svelte-ignore state_referenced_locally
  const start = task, minutes = start?.everyMinutes || 360, unitOf = minutes % 60 === 0 ? 60 : 1;
  let name = $state(start?.name ?? ''), kind = $state(start?.kind ?? ''), text = $state(start?.task ?? ''), when = $state(start?.everyMinutes ? 'every' : 'at'), at = $state(start?.at || '07:00');
  let days = $state(week.filter(d => start?.days.some(t => t.toLowerCase() === d.toLowerCase()))), number = $state(minutes / unitOf), unit = $state(unitOf), report = $state(start?.reports ?? true), problem = $state('');
  async function save() {
    const isDaily = when === 'at';
    const body = { name, kind, task: kind === '' ? text : '', report, at: isDaily ? at : '', days: isDaily ? days : [], everyMinutes: isDaily ? 0 : number * unit };
    const response = await call(on(server, start ? `/automations/${encodeURIComponent(start.name)}` : '/automations'), { text: JSON.stringify(body) }).catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (problem) return;
    close();
    refresh();
  }
</script>
<Dialog title={start ? 'Change the task' : 'New scheduled task'} {close} {save} {problem}>
  <label for="task-name">Name</label><input id="task-name" maxlength="60" required autocomplete="off" bind:value={name}>
  <label for="task-kind">What to do</label><select id="task-kind" bind:value={kind}><option value="">A task in your own words</option><option value="security">Security review</option><option value="cleanup">Look for space to free</option></select>
  {#if kind === ''}<label for="task-text">Task for the AI</label><textarea id="task-text" rows="4" maxlength="4000" required bind:value={text} placeholder="Look for errors in the log of the shop, and tell me which are new since the last report."></textarea>
    {#if aiProblem}<p class="warn">{aiProblem}</p>{/if}
    <p class="quiet">Each run also gets the report of the run before. Of a log, the AI sees the last 200 lines at most at a time, or the last ones with a word it looks for.</p>
    {#if readable}{#each [['Logs', readable.logs], ['Services', readable.services]] as const as [title, names] (title)}<p class="quiet">{title} the AI can read: {#if names.length === 0}none{:else}{#each names as n, i (n)}{i > 0 ? ', ' : ''}<code>{n}</code>{/each}{/if}</p>{/each}{/if}
  {:else}<p class="quiet">{product} collects the facts itself, so this report comes even without an AI.</p>{/if}
  <fieldset><legend>When</legend>
    <label class="choice"><input type="radio" name="task-when" value="at" bind:group={when}><span>At a time of day</span></label>
    {#if when === 'at'}<div class="under"><div class="row"><input class="short" type="time" aria-label="Time" required bind:value={at}><span class="quiet">in the time zone of the server, {zone}</span></div>
      <div class="row">{#each week as d (d)}<label class="choice"><input type="checkbox" value={d} bind:group={days}><span>{d.slice(0, 3)}</span></label>{/each}</div><p class="quiet">Without a day, it runs every day.</p></div>{/if}
    <label class="choice"><input type="radio" name="task-when" value="every" bind:group={when}><span>Again and again</span></label>
    {#if when === 'every'}<div class="under"><div class="row">every <input class="short" type="number" min="1" max="10080" aria-label="Number" required bind:value={number}><select class="short" aria-label="Unit" bind:value={unit}><option value={1}>minutes</option><option value={60}>hours</option></select></div></div>{/if}</fieldset>
  <label class="choice"><input type="checkbox" bind:checked={report}><span>Send a message also when all is fine</span></label>
  <p class="quiet">It only looks. If something should be done, it proposes an action and waits for your approval. Every run may use tokens of your AI.</p>
</Dialog>
