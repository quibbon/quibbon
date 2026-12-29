// The address for clients: signing in with a passkey, and the passkeys of the person.
import { call, message, refresh, signOut } from './app.svelte.ts';
import { create, sign, type Question } from './passkey.ts';
import { codeIn } from './roles.ts';

export interface Passkey { id: string; name: string; addedAt: string; lastUsed?: string | null; isThis: boolean }

class Entrance {
  /** Of the link that somebody opened. */
  code = $state('');
}
export const entrance = new Entrance();

/** @returns Whether this was opened with a link for a new passkey. */
export function readCode() {
  const code = codeIn(location.hash);
  if (!code) return false;
  // The code need not stay in the address. It works until it made a passkey, so the link can be opened again.
  history.replaceState(null, '', '/');
  entrance.code = code;
  signOut();
  return true;
}

async function post<T>(path: string, body: object = {}): Promise<T> {
  const response = await call(path, body);
  if (!response.ok) throw new Error(await message(response, response.status === 429 ? 'Too many attempts. Wait a minute.' : undefined));
  return response.status === 204 ? undefined as T : response.json();
}

export const invited = () => post<Question & { name: string }>('/client/invited', { value: entrance.code });

export async function join(name: string) {
  // A new question, because the one from opening the page may be too old by now.
  await post('/client/join', { ...await create(await invited()), code: entrance.code, name });
  entrance.code = '';
  await refresh();
}

export async function signIn() {
  const response = await call('/client/sign-in', await sign(await post<Question>('/client/ask')));
  if (!response.ok) throw new Error(response.status === 429 ? 'Too many attempts. Wait a minute.' : 'This passkey does not work here. It may have been removed, or you got a new link since.');
  await refresh();
}

export async function passkeys(): Promise<Passkey[]> {
  const response = await call('/me/passkeys');
  if (!response.ok) throw new Error(await message(response));
  return response.json();
}

/** Somebody with a passkey that is there allows another one. The answer is the question for the new one. */
export const allow = async () => post<Question>('/me/passkeys/confirm', await sign(await post<Question>('/me/passkeys/ask')));
export const add = async (question: Question, name: string) => post('/me/passkeys/add', { ...await create(question), name });
export const remove = async (id: string) => post(`/me/passkeys/${id}/remove`, await sign(await post<Question>('/me/passkeys/ask', { remove: id })));
