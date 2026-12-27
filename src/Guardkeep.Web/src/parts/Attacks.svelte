<script lang="ts">
  // Whether anybody looks for attacks here. Off by itself where another program does that already.
  import { changeWatched } from '../lib/act.ts';
  import { call, on, product, refresh } from '../lib/app.svelte.ts';
  import { ask, tell } from '../lib/talk.svelte.ts';
  import { count, labelOf, plain } from '../lib/text.ts';
  import type { Card, Found, Watched } from '../lib/types.ts';
  import Act from './Act.svelte';
  let { card, w, may }: { card: Card; w: Watched; may: boolean } = $props();
  const a = $derived(w.attacks), logs = $derived(w.logs);
  let isChoosing = $state(false), isLooking = $state(false), look = $state.raw<Found | null>(null), chosen = $state<string[]>([]);
  const offered = $derived([...(look?.webLogs ?? []), ...(a?.logs ?? []).filter(l => !look?.webLogs?.some(f => f.name === l)).map(name => ({ name, requests: 0 }))]);
  async function choose() {
    isChoosing = isLooking = true;
    look = null;
    const response = await call(on(card.name, '/look'), {}).catch(() => null);
    look = response?.ok ? await response.json() : null;
    chosen = a!.isOn && a!.logs.length > 0 ? [...a!.logs] : (look?.webLogs ?? []).map(l => l.name);
    isLooking = false;
  }
  async function save(attacks: { on: boolean; logs: string[] }) {
    const said = await changeWatched(card.name, { attacks });
    tell(said.isOk ? said.text : `Nothing was changed. ${said.text}`, !said.isOk);
    isChoosing = false;
    await refresh();
  }
  const stop = async () => { if (await ask('Stop looking for attacks?', `You no longer hear of password guessing, scanners and floods on ${labelOf(card)}.`, 'Switch off', true)) await save({ on: false, logs: a!.logs }); };
</script>
{#if a}
  <section class="card"><header><h2>Logs and attacks</h2>{#if may && !isChoosing}<div class="row"><button type="button" class={a.isOn ? 'small' : 'small primary'} onclick={choose}>{a.isOn ? 'Choose logs' : 'Switch on and choose logs'}</button>{#if a.isOn}<Act run={stop}>Switch off</Act>{/if}</div>{/if}</header><div class="body">
    {#if a.isOn && isChoosing}<p class="quiet">The logins to the server are always searched for password guessing.</p>
    {:else if a.isOn}<p class="quiet">Every minute, {product} searches these for attacks:</p>
      <ul class="items"><li><span>Logins to the server <span class="quiet">· for password guessing</span></span><span class="quiet">always</span></li>{#each a.logs as l (l)}<li><span>{plain(l)}<span class="quiet">{l.startsWith('docker:') ? ' · output of the container' : ' · log file'}, for scanners and floods</span></span><span class="quiet">chosen</span></li>{/each}</ul>
      {#if a.logs.length === 0}<p class="warn">No log of a web server is chosen, so scanners and floods are not noticed.</p>{/if}
    {:else}<p class="warn">{product} does not look for attacks on this server, so you do not hear of password guessing, scanners and floods from it.</p>{/if}
    {#if a.problem}<p class="bad">The last search did not work: {a.problem}</p>{/if}
    {#if isChoosing}
      {#if isLooking || !look}<p class="quiet" role="status">{isLooking ? 'Looking for logs of web servers…' : 'The logs could not be read.'}</p>{:else}
        {#if look.attackGuard}<p>{look.attackGuard} watches for attacks here too. With both, you hear of most attacks twice.</p>{/if}
        {#if offered.length === 0}<p>No log with visitors from the internet was found, so there is none to choose.</p>{:else}<div><p>Tick the logs to search, then save:</p>{#each offered as l (l.name)}<label class="choice"><input type="checkbox" value={l.name} bind:group={chosen}><span>{plain(l.name)} <span class="quiet">· {l.requests > 0 ? `${count(l.requests, 'recent request')} from the internet` : 'no recent request from the internet'}</span></span></label>{/each}</div>{/if}
        <p class="quiet">Offered are the containers and the log files in the settings that show visitors from the internet with their own addresses. Is a log file missing? On the server, run <code>sudo guardkeep edit</code> and add its name and path to <code>diagnostics.logs</code>.</p>{/if}
      {#if !isLooking}<div class="row">{#if look}<Act kind="primary" busy="Saving…" run={() => save({ on: true, logs: chosen })}>{a.isOn ? 'Save' : 'Watch for attacks'}</Act>{/if}<button type="button" onclick={() => { isChoosing = false; }}>Cancel</button></div>{/if}{/if}
    {#if logs}<p class="quiet">{logs.length === 0 ? 'No log file is in the settings for the AI to read when it looks into a problem.' : `When the AI looks into a problem, it may also read ${logs.length === 1 ? 'the log' : 'the logs'} ${logs.map(plain).join(', ')}, as the settings say.`}</p>{/if}</div></section>
{/if}
