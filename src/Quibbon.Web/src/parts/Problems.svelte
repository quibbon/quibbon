<script lang="ts">
  import { ignore } from '../lib/act.ts';
  import { app, linkTo, nameOf } from '../lib/app.svelte.ts';
  import { identifiedOf, isBusy, kindOf, since, stateOf, waits } from '../lib/text.ts';
  import type { PlacedProblem } from '../lib/types.ts';
  import Act from './Act.svelte';
  import Icon from './Icon.svelte';
  /** isNamed: each line says its server. canBeIgnored: those with a button for it. */
  let { list, isNamed = false, canBeIgnored = [] }: { list: PlacedProblem[]; isNamed?: boolean; canBeIgnored?: PlacedProblem[] } = $props();
  const more = (i: PlacedProblem) => [isNamed ? nameOf(i.of) : null, i.openedAt ? since(i.openedAt, app.now) : null, identifiedOf(i) || null, i.isCollected ? 'in the daily summary' : i.isSilent ? 'no messages' : null].filter(Boolean).map(t => ` · ${t}`).join('');
</script>
<ul class="items">
  {#each list as i (`${i.of}/${i.id}`)}
    <li><a class="problem" href={linkTo(i.of, i.id)}><Icon name={waits(i) ? 'alert' : i.state === 'resolved' || i.state === 'answered' ? 'check' : isBusy(i) ? 'clock' : 'dot'} kind={kindOf(i)} />
      <span><b>{i.title}</b><span class={waits(i) ? 'warn' : 'quiet'}>{app.say(stateOf(i))}</span><span class="quiet">{more(i)}</span></span></a>
      {#if canBeIgnored.some(c => c.id === i.id)}<Act run={() => ignore(i.of, [i])}>Ignore</Act>{/if}</li>
  {/each}
</ul>
