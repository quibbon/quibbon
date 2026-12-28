<script lang="ts">
  // It is asked for when somebody opens it, because every server has to look through its week.
  import { onMount } from 'svelte';
  import { app, call, message, noAnswer } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import { capital } from '../lib/text.ts';
  import type { WeekOf, WeekPlan } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  let plan = $state.raw<WeekPlan | null>(null), servers = $state.raw<WeekOf[] | null>(null), problem = $state('');
  const days = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'], isBad = (kind: string) => ['needsYou', 'disk', 'website'].includes(kind);
  async function read<T>(path: string): Promise<T | string> {
    const response = await call(path).catch(() => null);
    return response?.ok ? await response.json() as T : response ? message(response) : noAnswer;
  }
  async function readPlan() { const answer = await read<WeekPlan>('/week/plan'); if (typeof answer === 'string') problem = answer; else plan = answer; }
  onMount(() => { readPlan(); read<WeekOf[]>('/week').then(answer => { if (typeof answer === 'string') problem = answer; else servers = answer; }); });
  async function change(part: Partial<WeekPlan>) {
    const response = await call('/week/plan', { ...plan, ...part }).catch(() => null);
    if (!response?.ok) tell(response ? await message(response) : noAnswer, true);
    await readPlan();
  }
  async function send() {
    const response = await call('/week/send', {}).catch(() => null);
    tell(response?.ok ? 'It is on its way.' : response ? await message(response) : noAnswer, !response?.ok);
  }
</script>
<div class="head"><div><h1>Weekly summary</h1><p class="about">Problems, fixes, updates and what needs you, in one message a week{app.fleet.isHub ? ' about all servers' : ''}. No AI is used for it.</p></div></div>
{#if plan}<section class="card"><header><h2>When it is sent</h2>{#if app.mayAct}<Act run={send}>Send it now</Act>{/if}</header><div class="body"><div class="row"><label class="choice"><input type="checkbox" role="switch" checked={plan.isOn} disabled={!app.isAdmin} onclick={e => { e.preventDefault(); change({ isOn: !plan!.isOn }); }}><span>Send it every</span></label>
  <select class="short" aria-label="Day" disabled={!app.isAdmin} value={plan.day} onchange={e => change({ day: e.currentTarget.value })}>{#each days as d (d)}<option value={d}>{capital(d)}</option>{/each}</select>
  <input class="short" type="time" aria-label="Time" disabled={!app.isAdmin} required value={plan.at} onchange={e => { if (e.currentTarget.value) change({ at: e.currentTarget.value }); }}></div></div></section>{/if}
<section class="card"><header><h2>The last 7 days</h2></header><div class="body">{#if problem}<p class="bad" role="alert">{problem}</p>{:else if !servers}<p class="quiet" role="status">Every server looks through its week…</p>{:else}
  <ul class="items">{#each servers as s (s.name)}<li><div><b>{s.name}</b>{#if s.problem}<p class="warn">{s.problem}</p>{:else if s.lines.length === 0}<p class="quiet">Nothing happened.</p>{:else}{#each s.lines as l, i (i)}<p class={isBad(l.kind) ? 'warn' : 'quiet'}>{l.text}</p>{/each}{/if}</div>{#if s.isFine}<Chip kind="good" text="Fine" />{/if}</li>{/each}</ul>{/if}</div></section>
