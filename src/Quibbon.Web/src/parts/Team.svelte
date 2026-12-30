<script lang="ts">
  // For an owner: who belongs to the organisation, and its servers.
  import { app } from '../lib/app.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { ownRoles, type ClientRole } from '../lib/roles.ts';
  import { addServer, change, readTeam, signList, type Invited, type Member, type OwnServer, type Team } from '../lib/team.svelte.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { count, since, time } from '../lib/text.ts';
  import AddMember from '../dialogs/AddMember.svelte';
  import AddOwnServer from '../dialogs/AddOwnServer.svelte';
  import Act from './Act.svelte';
  import Chip from './Chip.svelte';
  import Icon from './Icon.svelte';
  import Menu from './Menu.svelte';
  let team = $state.raw<Team | null>(null), problem = $state('');
  async function read() {
    try { [team, problem] = [await readTeam(), '']; } catch (e) { problem = why(e); }
  }
  // Again whenever the page looks at the servers, so that a new passkey or server appears by itself.
  $effect(() => { void app.fleet; read(); });
  /** Nobody has to sign a list while there is no server that would look at it. */
  const mustSign = $derived(!!team?.toSign && (!team.isFirst || team.servers.some(s => s.needsOwner)));
  async function run(what: () => Promise<unknown>, said = '') {
    try { await what(); if (said) tell(said); } catch (e) { tell(why(e), true); }
    await read();
  }
  async function choose(m: Member, role: ClientRole) {
    if (await ask(`${m.name}: ${ownRoles[role].name.toLowerCase()}?`, `${ownRoles[role].text} You confirm this with your passkey.`, 'Yes, change it')) await run(() => change({ what: 'role', about: m.id, role }));
    else await read();
  }
  async function renew(m: Member) {
    if (m.passkeys && !await ask(`A new link for ${m.name}?`, `This is for somebody who lost every passkey. The old ones stop working here at once, and on your servers when you have signed the new list.`, 'Make a link', true)) return;
    await run(async () => { const invited = await change<Invited>({ what: 'code', about: m.id }); open(AddMember, { invited, hasMail: false, done: read }); });
  }
  async function remove(m: Member) {
    if (await ask(`Remove ${m.name}?`, `They are signed out at once.${m.role === 'look' ? '' : ' Then sign the new list, because your servers trust their passkey until you do.'}`, 'Remove', true)) await run(() => change({ what: 'remove', about: m.id }), `${m.name} is removed.`);
  }
  async function drop(s: OwnServer) {
    if (await ask(`Remove ${s.name}?`, 'It disappears here. Quibbon goes on running on the server itself. To end that too, run "sudo quibbon leave-hub" or "sudo quibbon uninstall" there.', 'Remove', true)) await run(() => change({ what: 'server', about: s.name }), `${s.name} is removed.`);
  }
  let days = $state('7');
  const letLook = (count: string) => run(() => change({ what: 'look', about: count }), count === '0' ? 'Nobody but your own people looks into your servers now.' : 'The people who run this page may look now.');
  const itemsOf = (s: OwnServer) => [{ text: 'Run the command again', run: () => run(() => addServer(s.name, true)) }, { text: 'Remove', isDangerous: true, run: () => drop(s) }];
</script>
{#if mustSign}<section class="card"><header><h2>Your signature is needed</h2></header><div class="body">
  <p>The people have changed, and your servers do not know that yet. {team!.people.some(m => m.waits) ? `They do not accept anything yet from: ${team!.people.filter(m => m.waits).map(m => m.name).join(', ')}.` : 'Until you sign, they still trust the people from before.'}</p>
  <div class="row"><Act kind="primary" run={() => signList(team!.toSign!)}>Look at the list and sign it</Act></div></div></section>{/if}
<section class="card"><header><h2>People</h2><button type="button" class="small" onclick={() => open(AddMember, { invited: null, hasMail: team?.hasMail === true, done: read })}><Icon name="plus" />Add a person</button></header><div class="body">
  {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !team}<p class="quiet" role="status">Loading…</p>{:else}
    <ul class="items">{#each team.people as m (m.id)}<li><div><p class="row"><b>{m.name}</b>{#if m.isMe}<Chip text="You" />{/if}{#if !m.passkeys}<Chip kind="warn" text="Has no passkey yet" />{:else if m.waits && mustSign}<Chip kind="warn" text="Not on your servers yet" />{/if}</p>
        <p class="quiet">{m.lastSignIn ? `Signed in ${since(m.lastSignIn, app.now)}, ${count(m.passkeys, 'passkey')}` : 'Never signed in'}</p></div>
      <div class="row">{#if m.isMe}<span>{ownRoles[m.role].name}</span>{:else}<select class="role" aria-label="Role of {m.name}" value={m.role} onchange={e => { const role = e.currentTarget.value as ClientRole; e.currentTarget.value = m.role; choose(m, role); }}>{#each Object.entries(ownRoles) as [id, r] (id)}<option value={id}>{r.name}</option>{/each}</select>
        <Menu label="More for {m.name}" items={[{ text: m.passkeys ? 'Lost every passkey' : 'New link', run: () => { renew(m); } }, { text: 'Remove', isDangerous: true, run: () => { remove(m); } }]} />{/if}</div></li>{/each}</ul>
    {#if team.people.filter(m => m.role === 'owner' && m.passkeys).length < 2 && team.people.some(m => m.isMe && m.passkeys < 2)}<p class="warn">There is one owner with one passkey. If it gets lost, you have to run a command on each server again. Add another device under "Passkeys".</p>{/if}
    <dl class="facts">{#each Object.values(ownRoles) as r (r.name)}<dt><b>{r.name}</b></dt><dd>{r.text}</dd>{/each}</dl>{/if}</div></section>
<section class="card"><header><h2>Servers</h2><button type="button" class="small" onclick={() => open(AddOwnServer)}><Icon name="plus" />Add a server</button></header><div class="body">
  {#if team && team.servers.length === 0}<p class="quiet">There is none yet.</p>{:else if team}
    <ul class="items">{#each team.servers as s (s.name)}<li><div><p class="row"><b>{s.name}</b>{#if s.isBehind}<Chip kind="warn" text="Does not know the newest list" />{/if}</p>
        <p class={s.isBehind ? 'warn' : 'quiet'}>{s.isBehind ? 'It trusts nobody who signed the list. Run the command on it again.' : s.isOnline ? s.needsOwner ? 'Trusts only the people on your list.' : 'The people who run this page look after it.' : s.hasConnected ? 'Not connected.' : 'Has not called yet.'}</p></div>
      <div class="row"><Menu label="More for {s.name}" items={itemsOf(s)} /></div></li>{/each}</ul>{/if}</div></section>
{#if team?.team}<section class="card"><header><h2>Help from the people who run this page</h2></header><div class="body">
  {#if team.team.looksUntil}<p>They may look into your servers until <b>{time(team.team.looksUntil)}</b>.</p><div class="row"><Act kind="" run={() => letLook('0')}>End it now</Act></div>
  {:else}<p>They see only the names of your servers and whether they are connected. If you want help, let them look for some days.</p>
    <div class="row"><label for="look-days">For</label><select id="look-days" bind:value={days}><option value="1">1 day</option><option value="7">7 days</option><option value="30">30 days</option></select><Act kind="" run={() => letLook(days)}>Let them look</Act></div>{/if}
  <p class="quiet">They can never change anything on your servers. When one of them looks, you see it under "What happened".</p></div></section>{/if}
