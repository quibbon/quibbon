<script lang="ts">
  // Who may sign in, and what each may do. Everybody else only sees their own account here.
  import { app, call, isEntrance, message, nameOf, noAnswer, product } from '../lib/app.svelte.ts';
  import { clientRoleOf, clientRoles, rightsOf, roles, type ClientRole } from '../lib/roles.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { count, day, millions, since, time } from '../lib/text.ts';
  import type { Account, AiUse, Client, People, Role, WayIn } from '../lib/types.ts';
  import Chip from '../parts/Chip.svelte';
  import ClientLog from '../parts/ClientLog.svelte';
  import Icon from '../parts/Icon.svelte';
  import Menu from '../parts/Menu.svelte';
  import MyAccess from '../parts/MyAccess.svelte';
  import MyAi from '../parts/MyAi.svelte';
  import MyAlerts from '../parts/MyAlerts.svelte';
  import Passkeys from '../parts/Passkeys.svelte';
  import Team from '../parts/Team.svelte';
  import AddPerson from '../dialogs/AddPerson.svelte';
  import ClientHistory from '../dialogs/ClientHistory.svelte';
  import ClientLimits from '../dialogs/ClientLimits.svelte';
  import EditClient from '../dialogs/EditClient.svelte';
  import EditEmail from '../dialogs/EditEmail.svelte';
  import SetAiKey from '../dialogs/SetAiKey.svelte';
  import ChangePassword from '../dialogs/ChangePassword.svelte';
  let all = $state.raw<People | null>(null), problem = $state('');
  async function read() {
    const response = await call('/accounts').catch(() => null);
    problem = response?.ok ? '' : response ? await message(response) : noAnswer;
    if (response?.ok) all = await response.json();
  }
  // Also when the role changes while the page is open.
  $effect(() => { if (app.isAdmin) read(); });
  async function send(a: Account, what: string, body: object) {
    const response = await call(`/accounts/${a.id}/${what}`, body).catch(() => null);
    if (!response?.ok) tell(response ? await message(response) : noAnswer, true);
    await read();
    return response?.ok ? response : null;
  }
  const add = (client = '') => open(AddPerson, { invitation: null, clients: all?.clients ?? [], client, entrance: all?.entrance ?? '', hasAlerts: all?.hasAlerts === true, hasMail: all?.hasMail === true, done: read });
  const edit = (client: Client | null) => open(EditClient, { client, others: (all?.clients ?? []).filter(c => c.id !== client?.id), done: read });
  async function removeClient(c: Client) {
    if (!await ask(`Remove ${c.name}?`, 'This only works when the client has no people and no servers any more.', 'Remove', true)) return;
    const response = await call(`/clients/${c.id}/remove`, {}).catch(() => null);
    if (!response?.ok) tell(response ? await message(response) : noAnswer, true);
    await read();
  }
  const clientOf = (a: Account) => a.client ? all?.clients?.find(c => c.id === a.client)?.name ?? 'A client that is gone' : '';
  /** Days, 0 on the last one. Both are days in UTC. */
  const leftOf = (last: string) => (Date.parse(last) - Date.parse(new Date(app.now).toISOString().slice(0, 10))) / 864e5;
  const setKey = (c: Client) => open(SetAiKey, { whose: `the servers of ${c.name}`, keep: async (key: string) => {
    const response = await call(`/clients/${c.id}/ai-key`, { key });
    if (!response.ok) throw new Error(await message(response));
    await read();
  } });
  async function removeKey(c: Client) {
    if (!await ask(`Remove the AI key of ${c.name}?`, 'Its servers use the AI of the hub again, up to the monthly amount of this client. Nobody can bring the key back from here.', 'Remove', true)) return;
    const response = await call(`/clients/${c.id}/ai-key/remove`, {}).catch(() => null);
    if (!response?.ok) tell(response ? await message(response) : noAnswer, true);
    await read();
  }
  const aiOf = (use: AiUse) => use.amount === 0 ? 'none from the hub' : use.amount != null ? `${use.percent}% of ${millions(use.amount)} million tokens used, until ${day(use.resetsOn)}` : `${millions(use.counted)} million tokens used this month, no limit`;
  const peopleOf = (c: Client) => (all?.accounts ?? []).filter(a => a.client === c.id).map(a => a.name);
  async function invite(a: Account) {
    if (!isWaiting(a) && !await ask(`A new code for ${a.name}?`, `${a.passkeys ? 'All passkeys of this account stop' : 'The old password stops'} working now, and every browser of this account is signed out.`, 'Make a code', true)) return;
    const response = await send(a, 'code', {});
    if (response) open(AddPerson, { invitation: await response.json(), clients: [], client: a.client ?? '', entrance: all?.entrance ?? '', done: read });
  }
  async function mailLink(a: Account) {
    if (!await ask(`Send ${a.name} a new link?`, `It goes to ${a.email}, works once, and for three days. ${a.passkeys ? 'All passkeys of this account stop working now, and every browser of it is signed out.' : 'A link from before stops working.'}`, 'Send the link', !!a.passkeys)) return;
    const response = await send(a, 'code', { mail: true });
    if (response) open(AddPerson, { invitation: await response.json(), clients: [], client: a.client ?? '', entrance: all?.entrance ?? '', done: read });
  }
  async function remove(a: Account) {
    if (await ask(`Remove ${a.name}?`, 'They are signed out at once. Phones and the Telegram chat of this account stop working too.', 'Remove', true)) await send(a, 'remove', {});
  }
  async function letClient(a: Account, role: ClientRole) {
    const r = clientRoles[role];
    if (role === 'look' || await ask(`${a.name}: ${r.name.toLowerCase()}?`, `This is for the servers of ${clientOf(a)}. ${r.text}`, 'Yes, change it')) await send(a, 'approve', rightsOf(role));
  }
  const status = (a: Account) => (a.lastSignIn ? `Signed in ${since(a.lastSignIn, app.now)}` : 'Never signed in') + (a.passkeys ? `, ${count(a.passkeys, 'passkey')}` : '');
  const isWaiting = (a: Account) => !a.hasPassword && !a.passkeys, usesLink = (a: Account) => !!a.client && !!all?.entrance, isOver = (a: Account) => !a.codeUntil || Date.parse(a.codeUntil) < app.now;
  /** Who gets alerts, and how. */
  function alertsOf(a: Account) {
    const mail = a.email && all?.hasMail && a.mailOn ? `by e-mail to ${a.email}` : '', here = a.browsers ? `in ${count(a.browsers, 'browser')}` : '';
    const off = a.email && !mail ? `${a.email} is not used, because ${all?.hasMail ? `${a.name} has not switched e-mails on` : 'this hub sends no e-mail'}.` : '';
    return [mail || here ? `Gets alerts ${[mail, here].filter(Boolean).join(' and ')}.` : 'Gets no alerts.', off].filter(Boolean).join(' ');
  }
  /** Then only the person gets a new link. */
  const isOwned = (a: Account) => all?.clients?.some(c => c.id === a.client && c.isOwned) === true;
  const items = (a: Account) => [...(isOwned(a) ? [] : [{ text: a.passkeys ? 'Lost passkey' : a.hasPassword ? 'Forgotten password' : 'New code', run: () => invite(a) }]), ...(usesLink(a) && all?.hasMail && a.email ? [{ text: a.passkeys ? 'Lost passkey, by e-mail' : 'Send a link by e-mail', run: () => mailLink(a) }] : []), ...(a.client && all?.hasAlerts ? [{ text: 'E-mail for alerts', run: () => { open(EditEmail, { account: a, hasMail: all?.hasMail === true, done: read }); } }] : []), { text: 'Remove', run: () => remove(a), isDangerous: true }];
  const ownerOf = (w: WayIn) => !w.hasOwner ? 'belongs to no account, so no role limits it' : w.owner ? `belongs to ${w.owner}, and may do what ${w.owner} may` : 'belonged to an account that is gone, so it does nothing any more';
</script>
<div class="head"><div><h1>{app.isAdmin ? 'People' : 'Your account'}</h1>{#if app.isAdmin}<p class="about">Who may sign in to this dashboard, and what each of them may do.</p>{/if}</div>{#if app.isAdmin}<button type="button" class="primary" onclick={() => add()}><Icon name="plus" />Add a person</button>{/if}</div>
<section class="card"><header><h2>You</h2>{#if app.me?.hasAccount && !isEntrance}<button type="button" class="small" onclick={() => open(ChangePassword)}>Change password</button>{/if}</header><div class="body">
  {#if app.me?.hasAccount}<p><b>{app.me.name}</b>{app.isClient ? '' : `, ${roles[app.me.role].name.toLowerCase()}`}</p><p class="quiet">{app.isClient ? `You see the servers of ${app.me.client ?? 'your company'}, and ${!app.me.mayApprove ? 'change nothing.' : !app.fleet.servers.some(s => s.signs) ? 'may approve or decline some fixes, each with your passkey. Everything else is for the people who look after them.' : app.me.isOwner ? 'decide what is done on them, each time with your passkey.' : 'may approve or decline fixes, each with your passkey, and ask the AI. An owner decides the rest.'}` : roles[app.me.role].own}</p>{#if isEntrance}<p><a href="/guide" target="_blank" rel="noopener">How to use this page</a></p>{/if}
  {:else}<p>You signed in with the token of the dashboard.</p><p class="quiet">It may do everything and always works, so nobody can be locked out. Whoever is root on the server can read it. In a team, give everybody an account, and keep the token for emergencies.</p>{/if}</div></section>
{#if isEntrance && app.me?.isOwner && !app.me.access?.hasEnded}<Team />{/if}
{#if app.isClient}<MyAccess /><MyAi />{/if}
{#if isEntrance}<MyAlerts /><Passkeys />{/if}
{#if app.isClient && !app.me?.access?.hasEnded}<section class="card"><header><h2>What happened</h2></header><div class="body"><ClientLog path="/me/log" /></div></section>{/if}
{#if app.isAdmin}
  <section class="card"><header><h2>Accounts</h2></header><div class="body">
    {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !all}<p class="quiet" role="status">Loading…</p>{:else if all.accounts.length === 0}<p class="quiet">There is none yet. With an account, {product} knows who approved what, and you decide how much each person may do.</p>{:else}
      <ul class="items">{#each all.accounts as a (a.id)}<li><div><p class="row"><b>{a.name}</b>{#if a.isMe}<Chip text="You" />{/if}{#if a.client}<Chip text={clientOf(a)} />{/if}{#if isWaiting(a)}<Chip kind="warn" text={isOver(a) ? 'The code is over' : usesLink(a) ? 'Has no passkey yet' : 'Has not chosen a password'} />{/if}</p><p class="quiet">{isWaiting(a) ? isOver(a) ? 'Make a new code.' : `The ${usesLink(a) ? 'link' : 'code'} works until ${time(a.codeUntil!)}.` : status(a)}</p>{#if a.client && all.hasAlerts}<p class="quiet">{alertsOf(a)}</p>{#if a.mailProblem}<p class="bad">The last e-mail was not sent: {a.mailProblem}</p>{/if}{/if}</div>
        <div class="row">{#if a.client}{#if a.mayApprove || usesLink(a)}<select class="role" aria-label="Role of {a.name}" value={clientRoleOf(a)} onchange={e => { const role = e.currentTarget.value as ClientRole; e.currentTarget.value = clientRoleOf(a); letClient(a, role); }}>{#each Object.entries(clientRoles) as [id, r] (id)}<option value={id}>{r.name}</option>{/each}</select>{:else}<span>{clientRoles.look.name}</span>{/if}{:else}<select class="role" aria-label="Role of {a.name}" value={a.role} disabled={a.isMe} onchange={e => send(a, 'role', { role: e.currentTarget.value as Role })}>{#each Object.entries(roles) as [id, r] (id)}<option value={id}>{r.name}</option>{/each}</select>{/if}{#if !a.isMe}<Menu label="More for {a.name}" items={items(a)} />{/if}</div></li>{/each}</ul>{/if}
    <dl class="facts">{#each Object.values(roles) as r (r.name)}<dt><b>{r.name}</b></dt><dd>{r.text}</dd>{/each}{#if all?.clients?.length}<dt><b>People of a client</b></dt><dd>See only the servers of their client.</dd>{#each Object.values(clientRoles) as r (r.name)}<dt>{r.name}</dt><dd>{r.text}</dd>{/each}{/if}</dl></div></section>
  {#if all?.clients}<section class="card"><header><h2>Clients</h2><button type="button" class="small" onclick={() => edit(null)}>Add a client</button></header><div class="body">
    {#if all.clients.length === 0}<p class="quiet">If you look after servers of other companies, add them here. The people of a client see only its servers, and can only look.</p>{:else}
      <ul class="items">{#each all.clients as c (c.id)}<li><div><b>{c.name}</b><p class="quiet">Servers{c.mostServers != null ? ` (${c.servers.length} of ${c.mostServers} at most)` : ''}: {c.servers.map(nameOf).join(', ') || 'none'}</p><p class="quiet">People: {peopleOf(c).join(', ') || 'none'}</p>{#if app.me?.isForCustomers}<p class="quiet">{c.teamLooksUntil ? `Your team may look into the servers until ${time(c.teamLooksUntil)}.` : 'Your team may not look into the servers.'}</p>{/if}{#if c.lastDay}<p class={leftOf(c.lastDay) < 0 ? 'bad' : leftOf(c.lastDay) <= 7 ? 'warn' : 'quiet'}>{leftOf(c.lastDay) < 0 ? `The access ended after ${day(c.lastDay)}.` : `Access until ${day(c.lastDay)}`}</p>{/if}{#if c.aiKey}<p class="quiet">AI: its own key, which ends with {c.aiKey.lastFour}</p>{#if c.aiKey.problem}<p class="bad">The key does not work. {c.aiKey.problem}</p>{/if}{:else if c.ai && (c.ai.amount != null || c.ai.counted > 0)}<p class={c.ai.amount && c.ai.percent! >= 80 ? 'warn' : 'quiet'}>AI: {aiOf(c.ai)}</p>{/if}</div>
        <div class="row"><button type="button" class="small" onclick={() => edit(c)}>Change</button><Menu label="More for {c.name}" items={[{ text: 'Limits', run: () => { open(ClientLimits, { client: c, done: read }); } }, { text: 'What happened', run: () => { open(ClientHistory, { client: c }); } }, ...(app.me?.isForCustomers ? [] : [{ text: c.aiKey ? 'Set another AI key' : 'Set an own AI key', run: () => { setKey(c); } }]), ...(c.aiKey && !app.me?.isForCustomers ? [{ text: 'Remove the AI key', run: () => removeKey(c) }] : []), { text: 'Add a person', run: () => add(c.id) }, { text: 'Remove', run: () => removeClient(c), isDangerous: true }]} /></div></li>{/each}</ul>
      <p class="quiet">The people of a client see only its servers, and can only look, except for fixes that you let somebody approve. {app.me?.isForCustomers ? 'Accounts without a client belong to your team, which looks into a server only while an owner of the client allows it.' : 'Accounts without a client belong to your team and see all servers.'}</p>{/if}
    {#if all.entrance}<p class="quiet">They sign in with a passkey at <b>{all.entrance}</b>.</p>{/if}</div></section>{/if}
  {#if all && (all.phones.length > 0 || all.telegram)}<section class="card"><header><h2>Phones and Telegram</h2></header><div class="body"><ul class="items">
    {#each all.phones as p (p.name)}<li><div><b>{p.name}</b><p class="quiet">This phone {ownerOf(p)}</p></div></li>{/each}
    {#if all.telegram}<li><div><b>Telegram chat</b><p class="quiet">It {ownerOf(all.telegram)}</p></div></li>{/if}</ul>
    <p class="quiet">Only the server itself can change this. A phone gets an account with <code>sudo quibbon add-phone NAME --for ACCOUNT</code>, and the chat with <code>telegram.account</code> in the settings.</p></div></section>{/if}
{/if}
