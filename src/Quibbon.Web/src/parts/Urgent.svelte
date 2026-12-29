<script lang="ts">
  // What waits for a person. Where the AI proposes one clear thing, it can be approved here, after its effect has been read.
  import { decide } from '../lib/act.ts';
  import { app, call, isPhone, linkTo, mayAct, nameOf, on } from '../lib/app.svelte.ts';
  import { since, stateText } from '../lib/text.ts';
  import type { Incident, PlacedProblem } from '../lib/types.ts';
  import Act from './Act.svelte';
  import Icon from './Icon.svelte';
  import Prose from './Prose.svelte';
  let { list }: { list: PlacedProblem[] } = $props();
  let known = $state.raw<Record<string, Incident>>({});
  const keyOf = (i: PlacedProblem) => `${i.of}/${i.id}/${i.state}`;
  const asked = new Set<string>();
  $effect(() => {
    for (const i of list.slice(0, 3)) {
      const key = keyOf(i);
      if (asked.has(key)) continue;
      asked.add(key);
      call(on(i.of, `/incidents/${encodeURIComponent(i.id)}`)).then(async r => { if (!r.ok) return void asked.delete(key); const got = await r.json(); known = { ...known, [key]: got }; }).catch(() => asked.delete(key));
    }
  });
  function fixOf(i: PlacedProblem) {
    const pending = known[keyOf(i)]?.proposals.filter(p => p.state === 'pending') ?? [];
    // A command that the AI wrote has to be read on the page of the problem.
    return pending.length === 1 && (app.isClient ? pending[0]!.effect : pending[0]!.action !== 'run_command' && mayAct(i.of)) ? pending[0]! : null;
  }
</script>
{#if list.length > 0}
  <section class="card urgent" aria-label={app.say('Needs you')}>
    <header><Icon name="alert" />{app.say(list.length === 1 ? stateText[list[0]!.state] : `${list.length} problems need you`)}{#if list.length === 1 && list[0]!.openedAt}<time datetime={list[0]!.openedAt}>{nameOf(list[0]!.of)}, {since(list[0]!.openedAt, app.now)}</time>{/if}</header>
    {#each list.slice(0, 8) as i (`${i.of}/${i.id}`)}
      {@const fix = fixOf(i)}{@const more = known[keyOf(i)]}
      <div class="body"><div><h2>{i.title}</h2>
        {#if list.length > 1}<p class="quiet">{nameOf(i.of)}{i.openedAt ? `, ${since(i.openedAt, app.now)}` : ''}</p>{/if}
        {#if more?.diagnosis && !isPhone}<Prose text={more.diagnosis.summary} />{/if}
        {#if fix}<p><b>Proposed:</b> {fix.preview}</p>{#if fix.effect}<p class="quiet">{fix.effect}</p>{/if}{/if}</div>
        <div class="row"><a class={['button', !(fix && !isPhone) && 'primary']} href={linkTo(i.of, i.id)}>{fix && isPhone ? 'Look at the fix' : app.isClient ? 'See what happened' : 'Look into it'}</a>
          {#if fix && !isPhone}<Act kind="primary" busy="Starting…" run={() => decide(i.of, i.id, i.title, fix, 'approve')}><Icon name="check" />{fix.effect ? 'Approve' : 'Approve and run'}</Act>{/if}</div></div>
    {/each}
  </section>
{/if}
