// The address for clients: signing in with a passkey, and the passkeys of the person.
import { call, message, refresh, signOut } from './app.svelte.ts';
import { create, sign, type Question } from './passkey.ts';
import { subscribe, subscription } from './push.ts';
import { codeIn, deviceCodeIn } from './roles.ts';

export interface Passkey { id: string; name: string; addedAt: string; lastUsed?: string | null; isThis: boolean }
/** browsers: how many of them get notifications, this one included. */
export interface MyAlerts { hasMail: boolean; email: string; mailOn: boolean; browsers: number; publicKey: string; isOnHere: boolean }
/** path: the QR code of the link, in a square of this size. */
export interface DeviceCode { id: string; link: string; until: string; size: number; path: string }

class Entrance {
  /** Of the link that somebody opened. */
  code = $state('');
  /** It is from another device of the same person, and no invitation. */
  isDevice = $state(false);
}
export const entrance = new Entrance();

/** @returns Whether this was opened with a link for a new passkey. */
export function readCode() {
  const device = deviceCodeIn(location.hash), code = device || codeIn(location.hash);
  if (!code) return false;
  // The code need not stay in the address. It works until it made a passkey, so the link can be opened again.
  history.replaceState(null, '', '/');
  [entrance.isDevice, entrance.code] = [device !== '', code];
  signOut();
  return true;
}

export async function post<T>(path: string, body: object = {}): Promise<T> {
  const response = await call(path, body);
  if (!response.ok) throw new Error(await message(response, response.status === 429 ? 'Too many attempts. Wait a minute.' : undefined));
  return response.status === 204 ? undefined as T : response.json();
}

export const invited = () => post<Question & { name: string; client?: string }>(entrance.isDevice ? '/client/device' : '/client/invited', { value: entrance.code });

export async function join(name: string) {
  // A new question, because the one from opening the page may be too old by now.
  await post(entrance.isDevice ? '/client/device/join' : '/client/join', { ...await create(await invited()), code: entrance.code, name });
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
/** For another device, which then adds a passkey of its own. */
export const makeDeviceCode = async () => post<DeviceCode>('/me/passkeys/device', await sign(await post<Question>('/me/passkeys/ask', { byCode: true })));
/** @returns Whether the code can still be used, and what it added. */
export async function deviceCode(id: string): Promise<{ isOpen: boolean; added?: { id: string; name: string } | null }> {
  const response = await call(`/me/passkeys/device/${id}`);
  if (!response.ok) throw new Error(await message(response));
  return response.json();
}
/** Without an answer it ends by itself, a little later. */
export const endDeviceCode = (id: string) => post(`/me/passkeys/device/${id}/end`).catch(() => {});
export const remove = async (id: string) => post(`/me/passkeys/${id}/remove`, await sign(await post<Question>('/me/passkeys/ask', { remove: id })));

/** endpoint: where this browser gets notifications, if it does. */
export async function alerts(endpoint?: string): Promise<MyAlerts> {
  const response = await call('/me/alerts');
  if (!response.ok) throw new Error(await message(response));
  return { ...await response.json(), isOnHere: !!endpoint && (await post<{ on: boolean }>('/me/alerts/browser/is', { endpoint })).on };
}

export async function switchMail(on: boolean) {
  await post('/me/alerts/mail', { on });
  return on ? 'E-mails are on. Send a test to see that they arrive.' : 'E-mails are off.';
}

export async function switchBrowser(my: MyAlerts) {
  if (my.isOnHere) {
    const own = await subscription();
    await post('/me/alerts/browser/off', { endpoint: own?.endpoint });
    await own?.unsubscribe();
    return 'Notifications are off in this browser.';
  }
  const address = await subscribe(my.publicKey);
  if (!address) return 'The browser does not allow it. Change that in its settings for this page.';
  try {
    await post('/me/alerts/browser', { ...address, ...await sign(await post<Question>('/me/alerts/browser/ask', { endpoint: address.endpoint })) });
  } catch (e) {
    await (await subscription())?.unsubscribe();
    throw e;
  }
  return 'Notifications are on in this browser. Send a test to see that they arrive.';
}

export const setAiKey = async (key: string) => post('/me/ai-key', { ...await sign(await post<Question>('/me/ai-key/ask', { remove: false })), key });
export const removeAiKey = async () => post('/me/ai-key/remove', await sign(await post<Question>('/me/ai-key/ask', { remove: true })));

export async function sendTest() {
  await post('/me/alerts/test');
  return 'Sent. It arrives in a moment.';
}
