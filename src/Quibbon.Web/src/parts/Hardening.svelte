<script lang="ts">
  // What the nightly hardening test found. The test is part of what is watched, so an older server or Windows sends none.
  import { act } from '../lib/act.ts';
  import { linkTo, mayChange, product } from '../lib/app.svelte.ts';
  import { count, isOpen, time } from '../lib/text.ts';
  import type { Card, HardeningItem, Kind, State } from '../lib/types.ts';
  import Act from './Act.svelte';
  import Chip from './Chip.svelte';
  import Command from './Command.svelte';
  let { card, state }: { card: Card; state: State } = $props();
  const watch = $derived(state.now?.watches?.find(w => w.id === 'hardening')), report = $derived(watch?.hardening);
  const open = $derived(report?.items.filter(i => !i.isAccepted) ?? []), accepted = $derived(report?.items.filter(i => i.isAccepted) ?? []);
  const levels: Record<HardeningItem['level'], [Kind, string]> = { urgent: ['bad', 'Urgent'], important: ['warn', 'Important'], tip: ['quiet', 'Tip'] };
  const problemOf = (item: HardeningItem) => state.incidents.find(i => i.isProblem && isOpen(i) && i.title === item.title);
</script>
{#if watch}<section class="card"><header><h2>Hardening test</h2>{#if mayChange(card)}<Act busy="Testing..." run={() => act(card.name, '/hardening/test')}>Test now</Act>{/if}</header><div class="body">
  <p class="quiet">Every night, {product} looks for what makes it easier than necessary to break into this server. It works with fixed rules, and changes nothing. {report ? `Last test: ${time(report.at)}.` : 'The first test runs soon.'}</p>
  {#if watch.problem}<p class="warn">The test did not work: {watch.problem}</p>{/if}
  {#if report}
    {#each report.notChecked as not (not)}<p class="warn">Could not be tested: {not}</p>{/each}
    {#if open.length === 0}<p>Nothing was found in {report.checked.join(', ')}.</p>{:else}<ul class="items">{#each open as item (item.name)}{@const problem = problemOf(item)}<li><div>
      <Chip kind={levels[item.level][0]} text={levels[item.level][1]} /> <b>{item.title}</b><p class="quiet">{item.why}</p>
      {#if item.steps.length > 0}<details><summary>What to do</summary><ol class="steps">{#each item.steps as step, n (n)}<li>{step.text}{#if step.command}<Command text={step.command} />{/if}</li>{/each}</ol></details>{/if}
      {#if problem}<p><a href={linkTo(card.name, problem.id)}>Open the problem</a> <span class="quiet">to ask the AI, or to mark it as intended</span></p>{/if}
    </div></li>{/each}</ul>{/if}
    {#if accepted.length > 0}<p class="quiet">{count(accepted.length, 'finding is', 'findings are')} marked as intended: {accepted.map(i => i.title).join('; ')}. To be asked again, choose "Undo" under "What you can take back".</p>{/if}
  {/if}
</div></section>{/if}
