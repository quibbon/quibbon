<script lang="ts">
  import { act } from '../lib/act.ts';
  import { app, linkTo, mayChange, mayManage } from '../lib/app.svelte.ts';
  import { ask, open } from '../lib/talk.svelte.ts';
  import { since, stateText, time } from '../lib/text.ts';
  import type { Automation, Card, State } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  import Icon from '../parts/Icon.svelte';
  import Menu from '../parts/Menu.svelte';
  import EditTask from '../dialogs/EditTask.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  // A hub may show a server whose version is older.
  const may = $derived(mayChange(card)), canEdit = $derived(mayManage(card) && state.alerts !== undefined);
  const path = (a: Automation) => `/automations/${encodeURIComponent(a.name)}`;
  const edit = (task: Automation | null) => open(EditTask, { server: card.name, task, zone: state.timeZone ?? '', readable: state.readable, aiProblem: state.aiProblem });
  const remove = async (a: Automation) => { if (await ask('Delete this task?', `"${a.name}" does not run any more. What it reported stays.`, 'Delete', true)) await act(card.name, `${path(a)}/delete`); };
  const items = (a: Automation) => [{ text: a.isPaused ? 'Resume' : 'Pause', run: () => act(card.name, `${path(a)}/pause`, a.isPaused ? 'off' : 'on') }, ...(a.isOwn ? [{ text: 'Change', run: () => edit(a) }, { text: 'Delete', run: () => remove(a), isDangerous: true }] : [])];
</script>
<section class="card"><header><h2>Scheduled tasks</h2>{#if canEdit}<button type="button" class="small primary" onclick={() => edit(null)}><Icon name="plus" size={14} />New task</button>{/if}</header><div class="body">
  {#if state.automations.length === 0}<p class="quiet">There is none yet. A task lets the AI look at something at fixed times, and reports what it found.</p>{:else}
    <ul class="items">{#each state.automations as a (a.name)}<li>
      <div><p class="row"><b>{a.name}</b>{#if a.isPaused}<Chip text="Paused" />{/if}</p><p class="quiet">{a.schedule}{a.isPaused ? '' : `, next ${time(a.next)}`}</p>{#if a.task}<p class="quiet clamp">{a.task}</p>{/if}
        {#if a.last}<p><a class="quiet" href={linkTo(card.name, a.last.id)}>Last run {since(a.last.openedAt, app.now)}: {a.last.isQuiet ? 'all fine' : app.say(stateText[a.last.state]).toLowerCase()}</a></p>{/if}</div>
      <div class="row">{#if may}<Act busy="Starting…" run={() => act(card.name, `${path(a)}/run`)}>Run now</Act>{/if}{#if canEdit}<Menu label="More for {a.name}" items={items(a)} />{/if}</div></li>{/each}</ul>{/if}</div></section>
