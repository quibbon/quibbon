'use strict';
// The app on a phone: signing in and deciding with a passkey, and alerts. It is loaded after app.js.

const code = /^#add\/([0-9a-f]{32})$/.exec(location.hash)?.[1] ?? '';
// The code works only once, so it need not stay in the address.
if (code) history.replaceState(null, '', '/');

const post = async (path, body = {}) => {
  const response = await call(path, body);
  if (!response.ok) throw new Error(await message(response));
  return response.status === 204 ? null : response.json();
};

/** Asks the phone to sign the question of the server, after a look at the face, the finger or the code of the screen lock. */
async function sign(question) {
  const options = JSON.parse(question.options);
  const key = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });
  return { ticket: question.ticket, credential: JSON.stringify(key.toJSON()) };
}

// The browser says the same when somebody cancels and when there is no passkey for this address.
const why = e => e.name === 'NotAllowedError' ? 'That was cancelled, or this phone has no passkey for this address.' : e.message;

let adding = code !== '';

function showPhoneLogin() {
  $('login-form').hidden = true;
  $('phone-form').hidden = false;
  $('phone-title').textContent = adding ? 'Add this phone' : 'Sign in';
  $('phone-go').textContent = adding ? 'Create a passkey' : 'Sign in';
  $('phone-text').textContent = adding ? 'The phone creates a passkey and keeps it. From then on, your face, finger or screen lock opens the dashboard.'
    : 'With the passkey of this phone. A new phone is added on the server with "sudo guardkeep add-phone NAME".';
  if (!window.PublicKeyCredential?.parseRequestOptionsFromJSON) {
    $('phone-error').textContent = 'This browser is too old for passkeys. Update it, or use another one.';
    $('phone-go').disabled = true;
  }
}

$('phone-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('phone-error').textContent = '';
  $('phone-go').disabled = true;
  try {
    if (adding) {
      const response = await call('/phone/invited', { value: code });
      if (response.status === 404) { adding = false; showPhoneLogin(); throw new Error('This code was used already, or its ten minutes are over. Run add-phone again for a new one.'); }
      if (!response.ok) throw new Error(await message(response));
      const question = await response.json();
      const key = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(JSON.parse(question.options)) });
      const added = await call('/phone/add', { code, ticket: question.ticket, credential: JSON.stringify(key.toJSON()) });
      if (!added.ok) throw new Error('The phone was not added. Run add-phone again for a new code.');
      adding = false;
    } else {
      const response = await call('/phone/sign-in', await sign(await post('/phone/ask')));
      if (!response.ok) throw new Error('This passkey is not known here. Was the phone removed?');
    }
    await start();
  } catch (error) {
    $('phone-error').textContent = why(error);
  } finally {
    $('phone-go').disabled = false;
  }
});

phone = {
  showLogin: showPhoneLogin,
  // The server gives a question for this one proposal. The signature is worth nothing for any other.
  async decide(server, path) {
    const kind = path.slice(path.lastIndexOf('/') + 1), base = on(server, path.slice(0, path.lastIndexOf('/')));
    try {
      const asked = await call(`${base}/confirm`, { kind });
      if (!asked.ok) return alert(asked.status === 409 ? 'That is not waiting any more.' : await message(asked));
      const response = await call(`${base}/${kind}`, await sign(await asked.json()));
      if (!response.ok) alert(response.status === 409 ? 'That is not waiting any more.' : await message(response));
    } catch (e) {
      alert(why(e));
    }
  },
};

// Alerts.

let push = null;
const bytes = text => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));

function showPush(note = '') {
  $('phone-push').hidden = false;
  const may = 'PushManager' in window && 'serviceWorker' in navigator;
  $('push').hidden = !may;
  $('push').textContent = push.on ? 'Switch alerts off' : 'Switch alerts on';
  $('push-test').hidden = !push.on;
  $('push-note').textContent = may ? note : 'For alerts, add this page to the home screen and open it from there.';
}

async function start() {
  await navigator.serviceWorker?.register('/worker.js').catch(() => null);
  const response = await call('/push').catch(() => null);
  if (response?.ok) {
    push = await response.json();
    // The browser may have dropped it, for example after its data was cleared.
    const registration = await navigator.serviceWorker?.getRegistration();
    if (push.on && !await registration?.pushManager?.getSubscription()) push.on = false;
    showPush();
  }
  refresh();
}

$('push').addEventListener('click', async () => {
  $('push').disabled = true;
  try {
    const { pushManager } = await navigator.serviceWorker.ready;
    if (push.on) {
      await (await pushManager.getSubscription())?.unsubscribe();
      await post('/push/off');
      push.on = false;
      return showPush('No alerts on this phone.');
    }
    if (await Notification.requestPermission() !== 'granted') return showPush('The phone does not allow it. Change that in the settings of the browser for this page.');
    // One for another key of the server would not work.
    await (await pushManager.getSubscription())?.unsubscribe();
    const { endpoint, keys } = (await pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: bytes(push.publicKey) })).toJSON();
    await post('/push', { endpoint, p256dh: keys.p256dh, auth: keys.auth });
    push.on = true;
    showPush('Alerts arrive on this phone.');
  } catch (e) {
    showPush(e.message);
  } finally {
    $('push').disabled = false;
  }
});
$('push-test').addEventListener('click', async () => {
  try {
    await post('/push/test');
    showPush('Sent. It arrives in a moment.');
  } catch (e) {
    showPush(e.message);
  }
});

if (code) showLogin(); else start();
