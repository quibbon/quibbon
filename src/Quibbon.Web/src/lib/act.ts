// What a button does on a server.
import { app, call, forgetPast, go, isEntrance, isPhone, linkTo, message, noAnswer, on, refresh, signs } from './app.svelte.ts';
import DecideFix from '../dialogs/DecideFix.svelte';
import { sign, why } from './passkey.ts';
import { ask, open, tell } from './talk.svelte.ts';
import { labelOf } from './text.ts';
import type { Problem, Proposal } from './types.ts';

/** @returns Whether it worked. If not, the person was told why. */
export async function act(server: string, path: string, text?: string): Promise<boolean> {
  try {
    const response = await call(on(server, path), text === undefined ? {} : { text });
    if (!response.ok) tell(response.status === 409 ? await message(response, path.endsWith('/run') ? 'The last run is not finished yet.' : 'That is not waiting any more.') : await message(response), true);
    else if (path.endsWith('/run')) go(linkTo(server, (await response.json()).id));
    return response.ok;
  } catch {
    tell(noAnswer, true);
    return false;
  } finally {
    forgetPast();
    refresh();
  }
}

/** The server gives a question for this one decision on what the page shows. The signature is worth nothing for any other. */
export async function decideSigned(server: string, incident: string, p: Proposal, how: Choice): Promise<{ succeeded: boolean; message: string }> {
  const base = on(server, pathOf(incident, p)), shown = { preview: p.preview, estimate: p.estimate ?? '', reason: p.reason };
  const asked = await call(`${base}/confirm`, { kind: how, shown });
  const response = asked.ok ? await call(`${base}/${how}`, { ...await sign(await asked.json()), shown }) : asked;
  if (!response.ok) throw new Error(await message(response));
  return response.status === 204 ? { succeeded: true, message: '' } : response.json();
}

/** Decides on a proposal. On a phone a passkey signs it, and somebody of a client reads first what exactly it is. */
export async function decide(server: string, incident: string, title: string, p: Proposal, how: Choice) {
  // Where the server wants the signature itself, the approval page shows all of it.
  if (isEntrance && !signs(server)) return open(DecideFix, { server, incident, title, proposal: p, how });
  if (!isPhone || signs(server)) return void await act(server, `${pathOf(incident, p)}/${how}`);
  try { await decideSigned(server, incident, p, how); } catch (e) { tell(why(e, 'phone'), true); } finally { refresh(); }
}
type Choice = 'approve' | 'decline';
const pathOf = (incident: string, p: Proposal) => `/incidents/${encodeURIComponent(incident)}/proposals/${encodeURIComponent(p.id)}`;

export async function ignore(server: string, list: Problem[]) {
  const isYes = await ask(list.length === 1 ? 'Ignore this problem?' : `Ignore all ${list.length} open problems?`,
    list.length === 1 ? `${list[0]!.title}. Its proposals are declined. You are told again only if it goes away and comes back.` : 'Their proposals are declined. You are told of one again only if it goes away and comes back.', 'Ignore');
  if (isYes) await act(server, '/incidents/ignore', JSON.stringify(list.map(i => i.id)));
}

/** Asks the AI something new. client: with a question about several servers, the id of the client that has them. Empty: those of the team. @returns Why it did not work, or nothing. */
export async function askAi(server: string, text: string, client = ''): Promise<string> {
  try {
    const response = await call(on(server, '/incidents'), { text, client });
    if (!response.ok) return await message(response);
    go(linkTo(server, (await response.json()).id));
    return '';
  } catch { return noAnswer; }
}

/** Changes what is watched. When the server has doubts, the person decides. known: doubts that it said already. @returns What it says, and whether it worked. */
export async function changeWatched(server: string, change: object, known = ''): Promise<{ isOk: boolean; text: string }> {
  const send = (anyway: boolean) => call(on(server, '/watched'), { text: JSON.stringify({ ...change, anyway }) });
  try {
    let response = known ? null : await send(false);
    if (!response || response.status === 409) {
      const doubts = response ? await message(response) : known;
      if (!await ask('Save it anyway?', doubts, 'Save anyway')) return { isOk: false, text: doubts };
      response = await send(true);
    }
    if (!response.ok) return { isOk: false, text: await message(response) };
    return { isOk: true, text: ['Saved.', ...(await response.json()).lines].join(' ') };
  } catch {
    return { isOk: false, text: noAnswer };
  }
}

export async function removeServer(name: string) {
  if (!await ask(`Remove ${name} from the hub?`, 'The hub refuses its key from now on. Run "sudo quibbon leave-hub" on the server too, so that it no longer trusts this hub.', 'Remove', true)) return;
  const response = await call(`/hub/servers/${encodeURIComponent(name)}/remove`, {}).catch(() => null);
  if (!response?.ok) return tell(response ? await message(response) : noAnswer, true);
  go('#fleet/overview');
  refresh();
}

export async function copy(text: string): Promise<boolean> {
  try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
}
export const fileName = (server: string) => { const card = app.fleet.servers.find(s => s.name === server); return (card ? labelOf(card) : server).replace(/[^A-Za-z0-9-]+/g, '-'); };
