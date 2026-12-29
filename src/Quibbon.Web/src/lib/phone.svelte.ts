// The app on a phone: signing in with a passkey, and alerts.
import { call, message, refresh } from './app.svelte.ts';
import { create, sign, why as whyOn, type Question } from './passkey.ts';
import { startWorker, subscribe, subscription } from './push.ts';

class Phone {
  isAdding = $state(false);
  problem = $state('');
  /** Null until it is known. */
  hasAlerts = $state<boolean | null>(null);
  note = $state('');
}
export const phone = new Phone();

let code = '', publicKey = '';

async function post(path: string, body: object = {}) {
  const response = await call(path, body);
  if (!response.ok) throw new Error(await message(response));
  return response.status === 204 ? null : response.json();
}

const why = (e: unknown) => whyOn(e, 'phone');

/** @returns Whether this was opened to add the phone. */
export function readCode() {
  code = /^#add\/([0-9a-f]{32})$/.exec(location.hash)?.[1] ?? '';
  // The code works only once, so it need not stay in the address.
  if (code) history.replaceState(null, '', '/');
  return phone.isAdding = code !== '';
}

export async function signIn() {
  phone.problem = '';
  try {
    if (phone.isAdding) {
      const response = await call('/phone/invited', { value: code });
      if (response.status === 404) { phone.isAdding = false; throw new Error('This code was used already, or its ten minutes are over. Run add-phone again for a new one.'); }
      if (!response.ok) throw new Error(await message(response));
      const question: Question = await response.json();
      const added = await call('/phone/add', { code, ...await create(question) });
      if (!added.ok) throw new Error('The phone was not added. Run add-phone again for a new code.');
      phone.isAdding = false;
    } else {
      const response = await call('/phone/sign-in', await sign(await post('/phone/ask')));
      if (!response.ok) throw new Error('This passkey is not known here. Was the phone removed?');
    }
    await start();
  } catch (e) { phone.problem = why(e); }
}

export async function start() {
  await startWorker();
  const response = await call('/push').catch(() => null);
  if (response?.ok) {
    const push: { publicKey: string; on: boolean } = await response.json();
    publicKey = push.publicKey;
    phone.hasAlerts = push.on && !!await subscription();
  }
  await refresh();
}

export async function switchAlerts() {
  phone.note = '';
  try {
    if (phone.hasAlerts) {
      await (await subscription())?.unsubscribe();
      await post('/push/off');
      phone.hasAlerts = false;
      phone.note = 'No alerts on this phone.';
      return;
    }
    const address = await subscribe(publicKey);
    if (!address) { phone.note = 'The phone does not allow it. Change that in the settings of the browser for this page.'; return; }
    await post('/push', address);
    phone.hasAlerts = true;
    phone.note = 'Alerts arrive on this phone.';
  } catch (e) { phone.note = why(e); }
}

export async function testAlerts() {
  try {
    await post('/push/test');
    phone.note = 'Sent. It arrives in a moment.';
  } catch (e) { phone.note = why(e); }
}
