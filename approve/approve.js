// The page where an owner signs. It has no connection to any server and stores nothing. What it shows is what gets signed: the question for the passkey
// is made here, from the text on the screen, and the server compares it with its own.
import { settings } from './settings.js';

const $ = id => document.getElementById(id);
const show = (id, on = true) => { $(id).hidden = !on; };
const fail = text => { $('problem').textContent = text; show('problem', !!text); };
const utf8 = new TextEncoder();

const toBase64 = buffer => btoa(Array.from(new Uint8Array(buffer), b => String.fromCharCode(b)).join('')).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
const fromBase64 = text => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));

/** The same as Statement.Challenge in Quibbon.Core. */
export async function challengeOf(s) {
  const parts = ['quibbon-statement-1', s.server, s.machine, s.number, s.subject, s.choice, s.text].map(p => utf8.encode(p));
  const all = parts.flatMap(p => [utf8.encode(`${p.length}:`), p]);
  const bytes = new Uint8Array(all.reduce((sum, p) => sum + p.length, 0));
  all.reduce((at, p) => { bytes.set(p, at); return at + p.length; }, 0);
  return new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
}

/** Makes visible what a screen would hide: control and direction characters, odd spaces, and halves of characters. */
export const visible = text => text.replace(/[^\P{C}\n]|[^\P{Z} ]/gu, c => `⟦U+${c.codePointAt(0).toString(16).toUpperCase().padStart(4, '0')}⟧`);

const choices = { approve: ['Approve this?', 'Approve with your passkey'], decline: ['Decline this?', 'Decline with your passkey'] };
const parts = ['server', 'machine', 'number', 'subject', 'choice', 'text'];

/** Null unless it is complete. */
function read(hash) {
  try {
    const asked = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(fromBase64(hash)));
    // Half a character becomes another one when it is signed.
    return parts.every(p => typeof asked[p] === 'string' && asked[p].isWellFormed()) && Object.hasOwn(choices, asked.choice) && asked.text.trim() && Array.isArray(asked.keys) && asked.keys.every(k => typeof k === 'string') ? asked : null;
  } catch { return null; }
}

const why = e => e.name === 'NotAllowedError' ? 'That was cancelled, or this device has no passkey for it. Nothing was approved.' : `It did not work: ${e.message}`;
const answer = result => location.replace(`${settings.app}/#signed/${toBase64(utf8.encode(JSON.stringify(result)))}`);

function decide(asked) {
  const [question, button] = choices[asked.choice];
  const text = visible(asked.text), machine = visible(asked.machine);
  $('question').textContent = question;
  $('machine').textContent = machine;
  $('server').textContent = visible(asked.server);
  $('text').textContent = text;
  $('sign').textContent = button;
  show('strange', text !== asked.text || machine !== asked.machine);
  show('decide');
  $('back').onclick = () => location.replace(`${settings.app}/`);
  $('sign').onclick = async () => {
    $('sign').disabled = true;
    fail('');
    try {
      const key = await navigator.credentials.get({ publicKey: {
        challenge: await challengeOf(asked), rpId: settings.domain, userVerification: 'required', timeout: 120000,
        allowCredentials: asked.keys.map(id => ({ type: 'public-key', id: fromBase64(id) })),
      } });
      answer({ id: toBase64(key.rawId), clientData: toBase64(key.response.clientDataJSON), authenticatorData: toBase64(key.response.authenticatorData), signature: toBase64(key.response.signature), number: asked.number, choice: asked.choice });
    } catch (e) { fail(why(e)); }
    $('sign').disabled = false;
  };
}

function create() {
  show('new');
  $('create').onclick = async () => {
    fail('');
    const name = $('name').value.trim();
    if (!/^[a-z0-9-]{1,40}$/.test(name)) { fail('Use small letters, digits and dashes.'); return; }
    $('create').disabled = true;
    try {
      const key = await navigator.credentials.create({ publicKey: {
        rp: { id: settings.domain, name: 'Quibbon' }, user: { id: crypto.getRandomValues(new Uint8Array(32)), name, displayName: name },
        challenge: crypto.getRandomValues(new Uint8Array(32)), pubKeyCredParams: [{ type: 'public-key', alg: -7 }, { type: 'public-key', alg: -257 }],
        authenticatorSelection: { residentKey: 'required', userVerification: 'required' }, attestation: 'none', timeout: 120000,
      } });
      $('line').textContent = `${name}=${toBase64(key.rawId)}.${toBase64(key.response.getPublicKey())}`;
      $('copy').onclick = () => navigator.clipboard.writeText($('line').textContent).then(() => { $('copy').textContent = 'Copied'; }, () => fail('Copying is not allowed here. Select the text instead.'));
      show('made');
    } catch (e) { fail(why(e)); }
    $('create').disabled = false;
  };
}

function start() {
  for (const id of ['decide', 'new', 'nothing', 'made', 'strange']) show(id, false);
  fail('');
  // Inside another page, that page could cover the text.
  if (self !== top) { fail('This page does not work inside another one.'); return; }
  if (typeof PublicKeyCredential === 'undefined') { fail('This browser is too old for passkeys. Update it, or use another one.'); return; }
  const hash = location.hash.slice(1);
  if (hash === 'new') { create(); return; }
  const asked = hash && read(hash);
  if (asked) decide(asked); else show('nothing');
}

addEventListener('hashchange', start);
start();
