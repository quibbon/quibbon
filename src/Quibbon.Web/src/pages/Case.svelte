<script lang="ts">
  // One problem: the answer first, what to do about it at its side, and below everything that was found on the way.
  import { act, decide, ignore } from '../lib/act.ts';
  import { app, call, cardOf, isManaged, isPhone, link, mayAct, message, nameOf, noAnswer, on, product, refresh, signs, whose } from '../lib/app.svelte.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { about, canIgnore, count, identifiedOf, isBusy, kindOf, stateOf, time } from '../lib/text.ts';
  import type { Entry, Proposal } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Chip from '../parts/Chip.svelte';
  import Command from '../parts/Command.svelte';
  import Icon, { type IconName } from '../parts/Icon.svelte';
  import Menu, { type Item } from '../parts/Menu.svelte';
  import Prose from '../parts/Prose.svelte';
  import AddNote from '../dialogs/AddNote.svelte';

  let reply = $state('');
  const of = $derived(app.at.of), incident = $derived(app.incident), base = $derived(`/incidents/${encodeURIComponent(app.at.incident)}`);
  // The list of the server knows more about it than the investigation. From another page, only the open ones are known.
  const isHere = $derived(app.at.server === of);
  const known = $derived((isHere ? app.state?.incidents : app.fleet.servers.find(s => s.name === of)?.problems)?.find(i => i.id === app.at.incident));
  const may = $derived(mayAct(of)), busy = $derived(!!incident && isBusy(incident)), now = $derived(incident ? { ...known, ...incident } : null);

  const actions = $derived.by((): Item[] => {
    if (!incident || !may || isPhone) return [];
    return [
      ...(incident.ruleKey && isHere && app.state?.memory ? [{ text: 'Add a note for the AI', icon: 'file' as const, run: () => open(AddNote, { server: of, incident }) }] : []),
      ...(known?.canBeSilent && (signs(of) ? app.me?.isOwner : app.isAdmin) ? [{ text: known.isSilent ? 'Send messages again' : 'No messages about this', icon: 'talk' as const, run: () => act(of, `/alerts/${incident.id}`, known.isSilent ? 'on' : 'off') }] : []),
      ...(known && canIgnore({ ...known, state: incident.state }) ? [{ text: 'Ignore', icon: 'off' as const, run: () => ignore(of, [known]) }] : []),
    ];
  });

  // The AI may see it differently, or not have looked at all. Whom to block is for a person to say.
  const isFree = $derived(may && !isPhone && isHere && !busy && !app.state?.blockingProblem), attacker = $derived(isFree ? known?.attacker : null), range = $derived(isFree ? known?.attackerRange : null);
  const block = $derived((attacker || range) ? app.state?.blocks.find(b => b.address === range) ?? app.state?.blocks.find(b => b.address === attacker) : undefined);
  const isProposed = (action: string) => incident?.proposals.some(p => p.action === action && (p.state === 'pending' || p.state === 'running'));
  const canBlock = $derived(!!attacker && !block && !isProposed('block_address')), canBlockRange = $derived(!!range && block?.address !== range && app.state?.actions.some(a => a.name === 'block_range') && !isProposed('block_range'));
  const others = $derived(canBlockRange ? new Set(app.state!.incidents.filter(i => i.attackerRange === range && i.attacker && i.attacker !== attacker).map(i => i.attacker)).size : 0);
  const notBlocking = $derived(known?.isAttack && incident?.state !== 'resolved' && isHere ? app.state?.blockingProblem : null);
  const blockIt = async (what: string, path: string, text: string) => { if (await ask(`Block ${what}?`, text, 'Block for 24 hours')) await act(of, `${base}/${path}`); };

  const said: Record<string, string> = { running: 'Running…', succeeded: 'Done', failed: 'Failed', declined: 'Declined' };
  const pending = $derived(incident?.proposals.filter(p => p.state === 'pending') ?? []), done = $derived(incident?.proposals.filter(p => p.state !== 'pending' && p.state !== 'expired') ?? []);
  /** Why this person cannot approve it here, or nothing. */
  const reasonOf = (p: Proposal) => app.isClient ? p.effect ? '' : p.whyNot ?? 'The people who look after your servers decide on this.' : cardOf(of)?.signs ? 'Waits for one of the people whom this server knows, with their passkey.' : !isManaged(of) ? 'Waits for approval on the server itself.' : !may ? 'Waits for an operator or an administrator. Your account may only look.'
    : p.action !== 'run_command' ? '' : isPhone ? 'The AI wrote this command, so it can only be approved on a computer.' : app.isAdmin ? '' : 'The AI wrote this command, so only an administrator may approve it.';
  const steps = $derived(incident?.diagnosis?.steps ?? []);
  // The last answer is shown at the top already.
  const last = $derived(incident?.entries.findLastIndex(e => e.kind === 'diagnosis') ?? -1), course = $derived(incident?.entries.filter((_, i) => i !== last || !incident.diagnosis) ?? []);

  // Such as that the AI of this month is used up.
  const stopped = $derived(incident?.entries.findLast(e => e.kind === 'note' && e.text.startsWith('The investigation stopped. '))?.text.slice('The investigation stopped. '.length));

  const names: Record<string, [IconName, string]> = { problem: ['alert', 'Problem'], task: ['clock', 'Scheduled task'], check: ['search', 'Checked'], rejected: ['refresh', 'The AI was corrected'], diagnosis: ['report', 'Earlier answer'], action: ['shield', 'Action'], note: ['file', 'Note'], person: ['person', 'You'] };
  /** A check says after its call what the AI wanted to know. */
  function titleOf(e: Entry): [string, string] {
    if (e.kind === 'check') {
      if (e.title === 'recent_changes()') return ['Looked at what changed before', ''];
      const cut = e.title.indexOf(', to find out: ');
      return cut < 0 ? [`Checked ${e.title}`, ''] : [e.title.slice(cut + 15).replace(/^./, c => c.toUpperCase()), e.title.slice(0, cut)];
    }
    if (e.kind === 'action') return [`Action: ${e.title}`, ''];
    if (e.kind === 'diagnosis' || e.kind === 'rejected') return [names[e.kind]![1], ''];
    return [e.title || (names[e.kind]?.[1] ?? e.kind), ''];
  }

  async function send(e: SubmitEvent) {
    e.preventDefault();
    const text = reply;
    reply = '';
    const response = await call(on(of, `${base}/messages`), { text }).catch(() => null);
    if (!response?.ok) { reply ||= text; tell(response ? await message(response) : noAnswer, true); }
    refresh();
  }
</script>
{#if !incident || !now}<p class="quiet" role="status">Loading…</p>{:else}
  <div class="head">
    <div><h1>{incident.title}</h1><div class="about"><Chip kind={kindOf(now)} text={app.say(stateOf(now))} /><a href={of === 'fleet' ? link('fleet') : link(of)}>{of === 'fleet' && incident.isProblem === false ? whose(incident.client) : nameOf(of)}</a>{#if incident.openedAt}<span>opened {time(incident.openedAt)}</span>{/if}{#if incident.resolvedAt}<span>ended {time(incident.resolvedAt)}</span>{/if}{#if identifiedOf(now)}<span>{identifiedOf(now)}</span>{/if}{#if known?.isSilent}<span>no messages about this</span>{/if}</div></div>
    {#if actions.length > 0}<Menu kind="" label="More for this problem" text="More" items={actions} />{/if}
  </div>
  {#if notBlocking}<p class="notice inside"><Icon name="alert" />{notBlocking}</p>{:else if block}<p class="good">{block.address} is blocked until {time(block.until)}. "Safety" ends that.</p>{/if}
  <div class="case">
    <article class="card" aria-label="Answer">
      {#if incident.diagnosis}{@const d = incident.diagnosis}
        <section class="part"><h2>{incident.isProblem === false || of === 'fleet' ? 'Answer' : 'What happened'}</h2><div class="answer"><Prose text={d.summary} /></div></section>
        {#if d.cause}<section class="part"><h2>Why</h2><Prose text={d.cause} /></section>{/if}
        {#if steps.length > 0}<section class="part"><h2>What to do</h2><ol class="steps">{#each steps as s, i (i)}<li><Prose text={s.text} />{#if s.command}<Command text={s.command} />{/if}</li>{/each}</ol>
          {#if steps.some(s => s.command)}<p class="quiet">The AI wrote these commands and {product} does not run them. Read each one before you do.</p>{/if}</section>{/if}
      {:else}<section class="part"><p class="quiet" role="status">{busy ? stateOf(now) : incident.state === 'resolved' ? 'It ended without an answer from the AI.' : stopped ? `There is no answer from the AI. ${stopped}` : incident.mayEndSoon ? 'Most outages are short. The AI looks for the cause if the website is still down in a few minutes. You can also ask it now.' : 'There is no answer from the AI yet.'}</p></section>{/if}
      {#if busy && incident.diagnosis}<section class="part"><p class="quiet" role="status">{stateOf(now)}</p></section>{/if}
    </article>
    <aside class="side-by" aria-label="What you can do">
      {#each pending as p (p.id)}
        <section class={['card fix', !reasonOf(p) && 'pending']}><header><Icon name="shield" />Proposed fix</header><div class="body">
          <p class="preview break">{p.preview}</p>{#if p.estimate}<p class="quiet">{p.estimate}</p>{/if}{#if p.effect}<p>{p.effect}</p>{/if}{#if app.isClient && reasonOf(p)}<p><b>You cannot approve this.</b> {reasonOf(p)}</p>{/if}<Prose text={p.reason} />
          {#if !app.isClient && reasonOf(p)}<p class="quiet">{reasonOf(p)}</p>{/if}
          {#if may || p.effect}<div class="row">{#if !reasonOf(p)}<Act kind="primary" busy="Starting…" run={() => decide(of, app.at.incident, incident!.title, p, 'approve')}><Icon name="check" />{p.effect ? 'Approve' : 'Approve and run'}</Act>{/if}<Act kind="" run={() => decide(of, app.at.incident, incident!.title, p, 'decline')}>Decline</Act></div>{/if}</div></section>
      {/each}
      {#if done.length > 0}<section class="card"><header><h2>What was proposed</h2></header><div class="body"><ul class="items">{#each done as p (p.id)}<li><div><p class="break"><b>{p.preview}</b></p>
        <p class={p.state === 'succeeded' ? 'good' : p.state === 'failed' ? 'bad' : 'quiet'}>{said[p.state] ?? p.state}{p.result ? `: ${p.result}` : ''}</p>
        {#if p.helped === true}<p class="good">The problem was gone after it.</p>{:else if p.helped === false}<p class="warn">The problem was still there after it.</p>{/if}
        <details><summary class="quiet">Why it was proposed</summary><Prose text={p.reason} /></details></div></li>{/each}</ul></div></section>{/if}
      {#if canBlock || canBlockRange}<section class="card"><header><h2>Block the attacker</h2></header><div class="body">
        {#if others > 0}<p>{count(others, 'other address', 'other addresses')} of the range {range} attacked here lately.</p>{/if}
        <div class="row">{#if canBlock}<Act kind="" run={() => blockIt(attacker!, 'block', `All traffic from ${attacker} to this server is blocked for 24 hours.`)}>Block {attacker}</Act>{/if}
          {#if canBlockRange}<Act kind="" run={() => blockIt(`the range ${range}`, 'block-range', `All traffic from the whole range ${range} is blocked for 24 hours. Others who use an address of it cannot reach this server either, and neither can you if yours is one of them.`)}>Block the range {range}</Act>{/if}</div></div></section>{/if}
      {#if may}<section class="card"><header><h2>Ask or give a hint</h2></header><form class="body" onsubmit={send}><label for="reply" class="unseen">Ask or give a hint</label>
        <textarea id="reply" rows="2" maxlength="4000" required bind:value={reply} placeholder={busy ? 'The AI is working…' : 'For example: could it be the backup?'} onkeydown={e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); if (!busy) e.currentTarget.form?.requestSubmit(); } }}></textarea>
        <div class="row"><button disabled={busy}>Send</button></div></form></section>{/if}
      {#if incident.identifiedBy === 'rules'}<p class="quiet">The rules explained this. No AI was used.</p>{/if}
      {#if incident.tokens}{@const t = incident.tokens}<p class="quiet">The AI used {t.isEstimated ? 'about ' : ''}{about(t.input + t.output)} tokens here: {about(t.input)} read and {about(t.output)} written, in {count(t.answers, 'step')}.{t.isEstimated ? ' This is an estimate, because the model does not say.' : ''}</p>{/if}
    </aside>
    <section class="card"><header><h2>What was found on the way</h2></header><ol class="course">
      {#each course as e, i (i)}{@const [title, detail] = titleOf(e)}
        <li><span class={['sign', e.kind === 'problem' ? 'warn' : e.kind === 'action' ? 'good' : '']}><Icon name={names[e.kind]?.[0] ?? 'dot'} /></span>
          <div class="what">
            {#if e.kind === 'person'}<div><b>{isPhone || of !== 'fleet' ? 'Question or hint' : 'Question'}</b><time class="quiet" datetime={e.at}>{time(e.at)}</time></div><p class="said break">{e.text}</p>
            {:else}<div><b>{title}</b><time class="quiet" datetime={e.at}>{time(e.at)}</time></div>
              {#if detail}<p class="call">{detail}</p>{/if}
              {#if e.kind === 'diagnosis'}<details><summary>Show it</summary><Prose text={e.text} /></details>
              {:else if e.kind === 'check' || e.kind === 'action' || e.kind === 'rejected'}{#if e.text}<details><summary>Show what it said</summary><pre>{e.text}</pre></details>{/if}
              {:else}<p class="break">{e.text}</p>{/if}{/if}</div></li>
      {/each}</ol></section>
  </div>
{/if}
