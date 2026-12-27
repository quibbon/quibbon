// The app on a phone: signing in and deciding with a passkey, and alerts.
import { call, message, on, refresh } from './app.svelte.ts';
import { tell } from './talk.svelte.ts';

class Phone {
  isAdding = $state(false);
  problem = $state('');
  /** Null until it is known. */
  hasAlerts = $state<boolean | null>(null);
  note = $state('');
}
export const phone = new Phone();
export const canSign = typeof PublicKeyCredential !== 'undefined' && 'parseRequestOptionsFromJSON' in PublicKeyCredential;
export const canAlert = 'PushManager' in window && 'serviceWorker' in navigator;

let code = '', publicKey = '';
type Question = { ticket: string; options: string };

async function post(path: string, body: object = {}) {
  const response = await call(path, body);
  if (!response.ok) throw new Error(await message(response));
  return response.status === 204 ? null : response.json();
}

/** Asks the phone to sign the question of the server, after a look at the face, the finger or the code of the screen lock. */
async function sign(question: Question) {
  const key = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(JSON.parse(question.options)) }) as PublicKeyCredential;
  return { ticket: question.ticket, credential: JSON.stringify(key.toJSON()) };
}

// The browser says the same when somebody cancels and when there is no passkey for this address.
const why = (e: unknown) => e instanceof Error ? e.name === 'NotAllowedError' ? 'That was cancelled, or this phone has no passkey for this address.' : e.message : String(e);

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
      const key = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(JSON.parse(question.options)) }) as PublicKeyCredential;
      const added = await call('/phone/add', { code, ticket: question.ticket, credential: JSON.stringify(key.toJSON()) });
      if (!added.ok) throw new Error('The phone was not added. Run add-phone again for a new code.');
      phone.isAdding = false;
    } else {
      const response = await call('/phone/sign-in', await sign(await post('/phone/ask')));
      if (!response.ok) throw new Error('This passkey is not known here. Was the phone removed?');
    }
    await start();
  } catch (e) { phone.problem = why(e); }
}

/** The server gives a question for this one proposal. The signature is worth nothing for any other. */
export async function decide(server: string, path: string): Promise<boolean> {
  const kind = path.slice(path.lastIndexOf('/') + 1), base = on(server, path.slice(0, path.lastIndexOf('/')));
  try {
    const asked = await call(`${base}/confirm`, { kind });
    const response = asked.ok ? await call(`${base}/${kind}`, await sign(await asked.json())) : asked;
    if (!response.ok) tell(response.status === 409 ? 'That is not waiting any more.' : await message(response), true);
    return response.ok;
  } catch (e) {
    tell(why(e), true);
    return false;
  }
}

export async function start() {
  await navigator.serviceWorker?.register('/worker.js').catch(() => null);
  const response = await call('/push').catch(() => null);
  if (response?.ok) {
    const push: { publicKey: string; on: boolean } = await response.json();
    publicKey = push.publicKey;
    // The browser may have dropped it, for example after its data was cleared.
    const registration = await navigator.serviceWorker?.getRegistration();
    phone.hasAlerts = push.on && !!await registration?.pushManager?.getSubscription();
  }
  await refresh();
}

const bytes = (text: string) => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));

export async function switchAlerts() {
  phone.note = '';
  try {
    const { pushManager } = await navigator.serviceWorker.ready;
    if (phone.hasAlerts) {
      await (await pushManager.getSubscription())?.unsubscribe();
      await post('/push/off');
      phone.hasAlerts = false;
      phone.note = 'No alerts on this phone.';
      return;
    }
    if (await Notification.requestPermission() !== 'granted') { phone.note = 'The phone does not allow it. Change that in the settings of the browser for this page.'; return; }
    // One for another key of the server would not work.
    await (await pushManager.getSubscription())?.unsubscribe();
    const { endpoint, keys } = (await pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: bytes(publicKey) })).toJSON();
    await post('/push', { endpoint, p256dh: keys?.p256dh, auth: keys?.auth });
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
