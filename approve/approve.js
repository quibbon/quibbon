// The page where an owner signs. It has no connection to any server, and stores only the codes of the passkeys that were on a list you signed. What it shows is what gets signed: the question for the passkey
// is made here, from the text on the screen, and the server compares it with its own.
import { settings } from './settings.js';

const $ = id => document.getElementById(id);
const show = (id, on = true) => { $(id).hidden = !on; };
const fail = text => { $('problem').textContent = text; show('problem', !!text); };
const utf8 = new TextEncoder();

const toBase64 = buffer => btoa(Array.from(new Uint8Array(buffer), b => String.fromCharCode(b)).join('')).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
const fromBase64 = text => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));

/** The same as Statement.Challenge in Quibbon.Core. */
export const challengeOf = s => hash('quibbon-statement-1', s.server, s.machine, s.number, s.subject, s.choice, s.text);
/** The same as PeopleList.Challenge there. */
export const challengeOfPeople = (list, number) => hash('quibbon-people-1', list.team, String(list.version), number, list.text);

async function hash(...texts) {
  const parts = texts.map(p => utf8.encode(p));
  const all = parts.flatMap(p => [utf8.encode(`${p.length}:`), p]);
  const bytes = new Uint8Array(all.reduce((sum, p) => sum + p.length, 0));
  all.reduce((at, p) => { bytes.set(p, at); return at + p.length; }, 0);
  return new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
}

/**
 * Makes visible what a screen would hide: control and direction characters, odd spaces, halves of characters, signs that look like nothing, more marks on
 * one letter than any language has, which can cover other lines, and long gaps, behind which something could follow that nobody scrolls to.
 */
export const visible = text => text
  .replace(/[^\P{C}\n]|[^\P{Z} ]|[\p{Default_Ignorable_Code_Point}\u2800]|(?<=\p{M}{3})\p{M}/gu, c => `⟦U+${c.codePointAt(0).toString(16).toUpperCase().padStart(4, '0')}⟧`)
  .replace(/ {17,}/g, gap => ` ⟦${gap.length} spaces⟧ `)
  .replace(/\n(?: *\n){3,}/g, gap => `\n⟦${gap.split('\n').length - 2} empty lines⟧\n`);

/** One element for each line. With more than one, the page numbers them, so that a long line cannot look like two. */
function lines(text) {
  const all = text.split('\n');
  $('text').replaceChildren(...all.map(line => { const part = document.createElement('span'); part.textContent = line || ' '; return part; }));
  $('text').classList.toggle('numbered', all.length > 1);
  $('long').textContent = `This text has ${all.length} lines. The buttons are below the last one.`;
  show('long', all.length > 12);
}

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
const answer = (result, kind = 'signed') => location.replace(`${settings.app}/#${kind}/${toBase64(utf8.encode(JSON.stringify(result)))}`);
const home = () => location.replace(`${settings.app}/`);
const partsOf = key => ({ id: toBase64(key.rawId), clientData: toBase64(key.response.clientDataJSON), authenticatorData: toBase64(key.response.authenticatorData), signature: toBase64(key.response.signature) });
const askFor = (challenge, keys) => navigator.credentials.get({ publicKey: {
  challenge, rpId: settings.domain, userVerification: 'required', timeout: 120000, allowCredentials: keys.map(id => ({ type: 'public-key', id: fromBase64(id) })),
} });

function decide(asked) {
  const [question, button] = choices[asked.choice];
  const text = visible(asked.text), machine = visible(asked.machine);
  $('question').textContent = question;
  $('machine').textContent = machine;
  $('server').textContent = visible(asked.server);
  lines(text);
  $('sign').textContent = button;
  show('strange', text !== asked.text || machine !== asked.machine);
  show('decide');
  $('back').onclick = home;
  $('sign').onclick = async () => {
    $('sign').disabled = true;
    fail('');
    try {
      const key = await askFor(await challengeOf(asked), asked.keys);
      answer({ ...partsOf(key), number: asked.number, choice: asked.choice });
    } catch (e) { fail(why(e)); }
    $('sign').disabled = false;
  };
}

const open = text => JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(fromBase64(text)));
const isKeys = keys => Array.isArray(keys) && keys.length > 0 && keys.every(k => typeof k === 'string' && /^[\w-]+$/.test(k));

/** The passkeys of a list. Null when a single line is not as PeopleList in Quibbon.Core writes it, so that nothing is signed that is not on the screen. */
export function readList(text) {
  const all = text.split('\n').map(line => /^(owner|approver) ([a-z0-9.-]{1,40}) ([\w-]{1,2000})\.([\w-]{1,2000})$/.exec(line));
  if (all.includes(null)) return null;
  const keys = all.map(([, role, name, id, key]) => ({ role, name, id, key }));
  const isSame = keys.every(k => keys.every(o => o === k || (o.id !== k.id && (o.name !== k.name || o.role === k.role))));
  return isSame && keys.some(k => k.role === 'owner') ? keys : null;
}

/** 80 bits of the hash of the passkey, in letters and digits that are hard to mix up. Nobody can make another passkey with the same. */
export async function codeOf(key) {
  const bytes = await hash('quibbon-code-1', key.id, key.key);
  let bits = '';
  for (const b of bytes.slice(0, 10)) bits += b.toString(2).padStart(8, '0');
  return bits.match(/.{5}/g).map(b => '0123456789abcdefghjkmnpqrstvwxyz'[parseInt(b, 2)]).join('').match(/.{4}/g).join(' ');
}

/** Whether this passkey made the answer. A page that was tampered with could otherwise name a passkey of its own as yours. */
export async function isBy(key, answered) {
  const data = new Uint8Array(answered.response.authenticatorData), client = new Uint8Array(await crypto.subtle.digest('SHA-256', answered.response.clientDataJSON));
  const signed = new Uint8Array([...data, ...client]), signature = new Uint8Array(answered.response.signature), spki = fromBase64(key.key);
  try {
    const curve = { name: 'ECDSA', namedCurve: 'P-256' };
    return await crypto.subtle.verify({ name: 'ECDSA', hash: 'SHA-256' }, await crypto.subtle.importKey('spki', spki, curve, false, ['verify']), pairOf(signature), signed);
  } catch { /* Windows Hello may use RSA. */ }
  try {
    const rsa = { name: 'RSASSA-PKCS1-v1_5', hash: 'SHA-256' };
    return await crypto.subtle.verify(rsa.name, await crypto.subtle.importKey('spki', spki, rsa, false, ['verify']), signature, signed);
  } catch { return false; }
}

/** A device writes the two numbers of a signature one after the other with their lengths, and the browser wants them with 32 bytes each. */
function pairOf(der) {
  const one = at => { const length = der[at + 1], number = der.slice(at + 2, at + 2 + length); return { number, end: at + 2 + length }; };
  const r = one(2), s = one(r.end), pair = new Uint8Array(64);
  for (const [i, { number }] of [r, s].entries()) { const short = number.slice(Math.max(0, number.length - 32)); pair.set(short, 32 * (i + 1) - short.length); }
  return pair;
}

/** With the name and the role, because a known passkey under the name of somebody else, or as an owner, is something new. */
const asSeen = (key, code) => `${key.role} ${key.name} ${code}`;
const seenKey = 'quibbon-people';
const seen = () => { try { const kept = JSON.parse(localStorage.getItem(seenKey) ?? '[]'); return Array.isArray(kept) ? kept : []; } catch { return []; } };
const remember = codes => { try { localStorage.setItem(seenKey, JSON.stringify([...new Set([...seen(), ...codes])].slice(-1000))); } catch { /* Then everybody is new here the next time. */ } };

/** So many lists are never signed. With a higher number, a hub that was broken into could leave no room for later ones. For a new server it is lower, because that one takes it as its first. */
const highest = { people: 1000000, add: 100000 };

/** @param what people: a new list. add: the same, and then the command for one more server. */
async function signPeople(what, asked) {
  const keys = readList(asked.text);
  if (!keys) { fail('This list cannot be read, so it cannot be signed. Go back and try again.'); return; }
  if (asked.version > highest[what]) { fail('The number of this list is far too high, so something is wrong with the page you came from. Nothing was signed.'); return; }
  if (what === 'add' && !/^[a-z0-9.-]+:\d{1,5}\/[0-9a-f]{64}$/.test(settings.hub)) { fail('This page does not know yet which hub your servers belong to, so it cannot make the command.'); return; }
  const known = seen(), codes = new Map(await Promise.all(keys.map(async k => [k, await codeOf(k)])));
  // A single passkey can only be the one that signs, and that is checked.
  const strange = keys.length > 1 ? keys.filter(k => !known.includes(asSeen(k, codes.get(k))) && !known.includes(asSeen({ ...k, role: 'owner' }, codes.get(k)))) : [], mustCompare = strange.length > 0;
  $('people-question').textContent = what === 'add' ? 'Who has a say on the new server?' : 'Is this list right?';
  $('people-what').textContent = what === 'add' ? 'Your server will trust these people, and nobody else. You sign that with your passkey, and then get the command.' : 'All your servers will trust these people, and nobody else. Whoever is not here can approve nothing any more.';
  const element = (tag, text, name = '') => { const made = document.createElement(tag); made.textContent = text; made.className = name; return made; };
  $('list').replaceChildren(...[...new Set(keys.map(k => k.name))].map(name => {
    const line = document.createElement('li'), own = keys.filter(k => k.name === name), unknown = own.filter(k => strange.includes(k));
    line.append(element('strong', name), ` ${own[0].role === 'owner' ? 'decides everything, also who is on this list' : 'approves and declines fixes'}, with ${own.length === 1 ? 'one passkey' : `${own.length} passkeys`}`);
    if (unknown.length) line.append(element('p', unknown.length === 1 ? 'New on this device, or in this role. The code of the passkey:' : 'New on this device, or in this role. The codes of the passkeys:', 'warning'), ...unknown.map(k => element('code', codes.get(k))));
    return line;
  }));
  show('compared-line', mustCompare);
  show('how', what === 'add');
  $('compared').checked = false;
  $('people-sign').textContent = 'Sign with your passkey';
  $('people-sign').disabled = mustCompare;
  $('compared').onchange = () => { $('people-sign').disabled = mustCompare && !$('compared').checked; };
  $('people-back').onclick = home;
  show('people');
  $('people-sign').onclick = async () => {
    $('people-sign').disabled = true;
    fail('');
    try {
      const number = toBase64(crypto.getRandomValues(new Uint8Array(24)));
      const answered = await askFor(await challengeOfPeople(asked, number), asked.keys);
      const mine = keys.find(k => k.id === toBase64(answered.rawId));
      if (mine?.role !== 'owner' || !await isBy(mine, answered)) fail('This passkey is not one of an owner on this list. Nothing was signed.');
      else {
        remember(keys.map(k => asSeen(k, codes.get(k))));
        const result = { ...partsOf(answered), number, version: asked.version };
        if (what === 'people') answer(result, 'people'); else showCommand(asked, mine, result);
      }
    } catch (e) { fail(why(e).replace('approved', 'signed')); }
    $('people-sign').disabled = false;
  };
}

/** Everything in it is from this page, or has only letters and digits that a shell leaves alone. */
function showCommand(asked, mine, result) {
  const owner = `${mine.name}=${mine.id}.${mine.key}`, link = `${settings.app}/#server/${asked.code}`, act = $('act').checked;
  $('install').textContent = `curl -fsSL ${settings.installer} | sudo sh -s -- --hub ${settings.hub} --owner '${owner}' --list ${asked.version}${act ? ' --act' : ''} --link '${link}'`;
  $('windows').textContent = `& "$env:ProgramFiles\\quibbon\\quibbon.ps1" join-hub '${settings.hub}' -Owner '${owner}' -List ${asked.version}${act ? ' -Act' : ''} -Link '${link}'`;
  $('copy-install').onclick = () => copy('install', 'copy-install');
  $('ran').onclick = () => answer(result, 'people');
  show('people', false);
  show('command');
  scrollTo(0, 0);
}

const copy = (from, button) => navigator.clipboard.writeText($(from).textContent).then(() => { $(button).textContent = 'Copied'; }, () => fail('Copying is not allowed here. Select the text instead.'));

/** For somebody whom an owner is about to put on the list. The code is only shown after the passkey signed something, so it is the code of this passkey and of no other. */
function showCode(keys) {
  show('code');
  show('code-made', false);
  $('code-back').onclick = home;
  $('show-code').onclick = async () => {
    fail('');
    try {
      const answered = await askFor(crypto.getRandomValues(new Uint8Array(32)), keys.map(k => k.id));
      const mine = keys.find(k => k.id === toBase64(answered.rawId));
      if (!mine || !await isBy(mine, answered)) { fail('This is not the passkey that Quibbon has for you. Tell the owner, and do not go on.'); return; }
      $('my-code').textContent = await codeOf(mine);
      show('code-made');
    } catch (e) { fail(why(e).replace(' Nothing was approved.', '')); }
  };
}

function readPeople(hash) {
  try {
    const asked = open(hash);
    return typeof asked.team === 'string' && /^[A-Za-z0-9]{1,64}$/.test(asked.team) && Number.isSafeInteger(asked.version) && asked.version > 0 && typeof asked.text === 'string' && isKeys(asked.keys) ? asked : null;
  } catch { return null; }
}

function readCode(hash) {
  try {
    const keys = open(hash);
    return Array.isArray(keys) && keys.length > 0 && keys.every(k => isKeys([k.id, k.key])) ? keys : null;
  } catch { return null; }
}

/** The lines of the passkeys made since the page was opened. */
const made = [];
/** What root runs on the server. The line alone, as long as it is not known which hub the servers belong to. */
const command = () => settings.hub ? `sudo quibbon join-hub ${settings.hub}${made.map(line => ` --owner '${line}'`).join('')}` : made.join('\n');

function create() {
  show('new');
  $('create').onclick = async () => {
    fail('');
    const name = $('name').value.trim();
    if (!/^[a-z0-9-]{1,40}$/.test(name)) { fail('Use small letters, digits and dashes.'); return; }
    if (made.some(line => line.startsWith(`${name}=`))) { fail('Every passkey needs its own name, such as anna-phone.'); return; }
    $('create').disabled = true;
    try {
      const key = await navigator.credentials.create({ publicKey: {
        rp: { id: settings.domain, name: 'Quibbon' }, user: { id: crypto.getRandomValues(new Uint8Array(32)), name, displayName: name },
        challenge: crypto.getRandomValues(new Uint8Array(32)), pubKeyCredParams: [{ type: 'public-key', alg: -7 }, { type: 'public-key', alg: -257 }],
        authenticatorSelection: { residentKey: 'required', userVerification: 'required' }, attestation: 'none', timeout: 120000,
        // A second one is only of use somewhere else.
        excludeCredentials: made.map(line => ({ type: 'public-key', id: fromBase64(line.slice(line.indexOf('=') + 1).split('.')[0]) })),
      } });
      made.push(`${name}=${toBase64(key.rawId)}.${toBase64(key.response.getPublicKey())}`);
      $('line').textContent = command();
      $('copy').textContent = 'Copy';
      $('name').value = '';
      $('create').textContent = 'Create another passkey';
      show('second', made.length === 1);
      $('copy').onclick = () => copy('line', 'copy');
      show('made');
    } catch (e) { fail(e.name === 'InvalidStateError' ? 'This device has one of these passkeys already. Choose another device, or a security key.' : why(e)); }
    $('create').disabled = false;
  };
}

function start() {
  for (const id of ['decide', 'new', 'nothing', 'strange', 'long', 'people', 'command', 'code']) show(id, false);
  fail('');
  // Inside another page, that page could cover the text.
  if (self !== top) { fail('This page does not work inside another one.'); return; }
  if (typeof PublicKeyCredential === 'undefined') { fail('This browser is too old for passkeys. Update it, or use another one.'); return; }
  const hash = location.hash.slice(1);
  if (hash === 'new') { create(); return; }
  const [, kind, rest] = /^(people|add|code)\/(.+)$/.exec(hash) ?? [];
  if (kind === 'code') { const keys = readCode(rest); if (keys) showCode(keys); else show('nothing'); return; }
  if (kind) {
    const list = readPeople(rest);
    if (list && (kind === 'people' || /^[0-9a-f]{32}$/.test(list.code))) signPeople(kind, list); else show('nothing');
    return;
  }
  const asked = hash && read(hash);
  if (asked) decide(asked); else show('nothing');
}

addEventListener('hashchange', start);
start();
