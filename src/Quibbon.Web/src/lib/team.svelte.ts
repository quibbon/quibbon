// For an owner: the people and the servers of their own organisation. Changes here take a passkey. Whose passkey counts on the servers is a list that the
// owner signs on the approval page, and that the servers check themselves.
import { app, call, leave, message, refresh, takeOrder } from './app.svelte.ts';
import { post } from './entrance.svelte.ts';
import { sign, type Question } from './passkey.ts';
import type { ClientRole } from './roles.ts';
import { tell } from './talk.svelte.ts';
import { fromBase64Url } from './text.ts';

/** waits: a passkey of theirs is not on the signed list yet. */
export interface Member { id: string; name: string; role: ClientRole; passkeys: number; email: string; addedAt: string; lastSignIn?: string | null; codeUntil?: string | null; isMe: boolean; waits: boolean }
/** isBehind: it knows nobody who signed the list, so only the command helps. */
export interface OwnServer { name: string; isOnline: boolean; needsOwner: boolean; hasConnected: boolean; isBehind: boolean }
/** team: whether the people who run this page may look. Nothing: they look after the servers anyway. */
export interface ToSign { team: string; version: number; text: string; me: string; keys: string[] }
export interface Team { people: Member[]; toSign?: ToSign | null; isFirst: boolean; servers: OwnServer[]; hasMail: boolean; team?: { looksUntil?: string | null } | null }
export interface Invited { name: string; link?: string; sentTo?: string; until: string; problem?: string }
interface Change { what: 'add' | 'role' | 'code' | 'remove' | 'server' | 'look'; about?: string; name?: string; role?: ClientRole; email?: string; mail?: boolean }

export async function readTeam(): Promise<Team> {
  const response = await call('/team');
  if (!response.ok) throw new Error(await message(response));
  return response.json();
}

/** With a passkey, which signs exactly this change. */
export const change = async <T = void>(wanted: Change): Promise<T> => {
  const all = { about: '', name: '', role: '', email: '', mail: false, ...wanted };
  return post<T>('/team', { ...all, ...await sign(await post<Question>('/team/ask', all)) });
};

const start = '#people/';
/** To the approval page, which shows the whole list. Nobody comes back to the caller. */
export const signList = (list: ToSign) => leave('people', list, { path: '/team/list', body: {}, number: '', back: location.hash });
/** There the owner signs, and gets the command. */
export async function addServer(name: string, again = false) {
  const made = await post<{ code: string; list: ToSign }>('/team/servers', { name, again });
  return leave('add', { ...made.list, code: made.code }, { path: '/team/list', body: { text: name }, number: '', back: '#fleet/overview' });
}
/** So that an owner can compare it. The approval page shows it, and only to whoever has the passkey. */
export async function showMyCode() {
  const response = await call('/me/passkeys/keys');
  if (!response.ok) throw new Error(await message(response));
  return leave('code', await response.json(), { path: '', body: {}, number: '', back: location.hash });
}

/** When an owner comes back with a signature. @returns Whether that is why this page was opened. */
export function finishList(): boolean {
  if (!location.hash.startsWith(start)) return false;
  let answer: Record<string, unknown> | null = null;
  try { answer = JSON.parse(fromBase64Url(location.hash.slice(start.length))); } catch { /* It is something else. */ }
  const order = takeOrder();
  history.replaceState(null, '', order?.back || '#');
  // A link from somewhere else does nothing.
  if (!answer || order?.path !== '/team/list') { refresh(); tell('There is nothing here that waits for this signature. Try again.', true); return true; }
  const { version, number, id, clientData, authenticatorData, signature } = answer, server = order.body.text;
  (async () => {
    await refresh();
    try {
      await post(order.path, { version, number, signature: { id, clientData, authenticatorData, signature } });
      tell(!server ? 'Signed. Your servers get the new list now, and those that are away as soon as they are back.'
        : app.fleet.servers.some(s => s.name === server && s.online) ? `${server} is here.` : `${server} appears here when it calls, usually within a minute after the command.`);
    } catch (e) { tell(e instanceof Error ? e.message : String(e), true); } finally { refresh(); }
  })();
  return true;
}
