<script lang="ts">
  // Who may sign in, and what each may do. Everybody else only sees their own account here.
  import { app, call, message, noAnswer, product } from '../lib/app.svelte.ts';
  import { roles } from '../lib/roles.ts';
  import { ask, open, tell } from '../lib/talk.svelte.ts';
  import { since, time } from '../lib/text.ts';
  import type { Account, People, Role, WayIn } from '../lib/types.ts';
  import Chip from '../parts/Chip.svelte';
  import Icon from '../parts/Icon.svelte';
  import Menu from '../parts/Menu.svelte';
  import AddPerson from '../dialogs/AddPerson.svelte';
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
  const add = () => open(AddPerson, { invitation: null, done: read });
  async function invite(a: Account) {
    if (a.hasPassword && !await ask(`A new code for ${a.name}?`, 'The old password stops working now, and every browser of this account is signed out.', 'Make a code', true)) return;
    const response = await send(a, 'code', {});
    if (response) open(AddPerson, { invitation: await response.json(), done: read });
  }
  async function remove(a: Account) {
    if (await ask(`Remove ${a.name}?`, 'They are signed out at once. Phones and the Telegram chat of this account stop working too.', 'Remove', true)) await send(a, 'remove', {});
  }
  const status = (a: Account) => a.lastSignIn ? `Signed in ${since(a.lastSignIn, app.now)}` : 'Never signed in';
  const isWaiting = (a: Account) => !a.hasPassword, isOver = (a: Account) => !a.codeUntil || Date.parse(a.codeUntil) < app.now;
  const items = (a: Account) => [{ text: a.hasPassword ? 'Forgotten password' : 'New code', run: () => invite(a) }, { text: 'Remove', run: () => remove(a), isDangerous: true }];
  const ownerOf = (w: WayIn) => !w.hasOwner ? 'belongs to no account, so no role limits it' : w.owner ? `belongs to ${w.owner}, and may do what ${w.owner} may` : 'belonged to an account that is gone, so it does nothing any more';
</script>
<div class="head"><div><h1>{app.isAdmin ? 'People' : 'Your account'}</h1>{#if app.isAdmin}<p class="about">Who may sign in to this dashboard, and what each of them may do.</p>{/if}</div>{#if app.isAdmin}<button type="button" class="primary" onclick={add}><Icon name="plus" />Add a person</button>{/if}</div>
<section class="card"><header><h2>You</h2>{#if app.me?.hasAccount}<button type="button" class="small" onclick={() => open(ChangePassword)}>Change password</button>{/if}</header><div class="body">
  {#if app.me?.hasAccount}<p><b>{app.me.name}</b>, {roles[app.me.role].name.toLowerCase()}</p><p class="quiet">{roles[app.me.role].own}</p>
  {:else}<p>You signed in with the token of the dashboard.</p><p class="quiet">It may do everything and always works, so nobody can be locked out. Whoever is root on the server can read it. In a team, give everybody an account, and keep the token for emergencies.</p>{/if}</div></section>
{#if app.isAdmin}
  <section class="card"><header><h2>Accounts</h2></header><div class="body">
    {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !all}<p class="quiet" role="status">Loading…</p>{:else if all.accounts.length === 0}<p class="quiet">There is none yet. With an account, {product} knows who approved what, and you decide how much each person may do.</p>{:else}
      <ul class="items">{#each all.accounts as a (a.id)}<li><div><p class="row"><b>{a.name}</b>{#if a.isMe}<Chip text="You" />{/if}{#if isWaiting(a)}<Chip kind="warn" text={isOver(a) ? 'The code is over' : 'Has not chosen a password'} />{/if}</p><p class="quiet">{isWaiting(a) ? isOver(a) ? 'Make a new code.' : `The code works until ${time(a.codeUntil!)}.` : status(a)}</p></div>
        <div class="row"><select class="role" aria-label="Role of {a.name}" value={a.role} disabled={a.isMe} onchange={e => send(a, 'role', { role: e.currentTarget.value as Role })}>{#each Object.entries(roles) as [id, r] (id)}<option value={id}>{r.name}</option>{/each}</select>{#if !a.isMe}<Menu label="More for {a.name}" items={items(a)} />{/if}</div></li>{/each}</ul>{/if}
    <dl class="facts">{#each Object.values(roles) as r (r.name)}<dt><b>{r.name}</b></dt><dd>{r.text}</dd>{/each}</dl></div></section>
  {#if all && (all.phones.length > 0 || all.telegram)}<section class="card"><header><h2>Phones and Telegram</h2></header><div class="body"><ul class="items">
    {#each all.phones as p (p.name)}<li><div><b>{p.name}</b><p class="quiet">This phone {ownerOf(p)}</p></div></li>{/each}
    {#if all.telegram}<li><div><b>Telegram chat</b><p class="quiet">It {ownerOf(all.telegram)}</p></div></li>{/if}</ul>
    <p class="quiet">Only the server itself can change this. A phone gets an account with <code>sudo guardkeep add-phone NAME --for ACCOUNT</code>, and the chat with <code>telegram.account</code> in the settings.</p></div></section>{/if}
{/if}
