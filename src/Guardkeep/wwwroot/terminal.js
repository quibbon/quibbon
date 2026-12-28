'use strict';

const $ = id => document.getElementById(id);
const post = (path, body, signal) => fetch('/api/terminal' + path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal });

if (document.body.dataset.password === 'yes') $('hint').textContent = `After that, the server asks for the password of ${document.body.dataset.account}, as with a login.`;

// Who signed in with an account has no token, and gives the password again.
fetch('/api/me').then(async r => { if (r.ok && (await r.json()).hasAccount) $('asked').textContent = 'Your password for the dashboard'; }).catch(() => {});

const screen = new Terminal({ cursorBlink: true, scrollback: 5000, fontFamily: 'ui-monospace, "Cascadia Mono", Consolas, monospace', fontSize: 14, theme: { background: '#0e1311', foreground: '#e6ece9' } });
const fit = new FitAddon.FitAddon();
screen.loadAddon(fit);
screen.open($('screen'));

let id = null;
let stop = null;
let waiting = '';
let size = null;
let isSending = false;

// One request after the other, because letters that overtake each other are wrong commands. What is typed meanwhile goes together.
async function send() {
  if (isSending || !id) return;
  isSending = true;
  try {
    while (id && (waiting || size)) {
      const cut = waiting.length > 16000 ? (/[\uD800-\uDBFF]/.test(waiting[15999]) ? 15999 : 16000) : waiting.length;
      const body = { text: waiting.slice(0, cut), rows: size?.rows ?? 0, columns: size?.cols ?? 0 };
      waiting = waiting.slice(cut);
      size = null;
      if (!(await post('/' + id, body)).ok) break;
    }
  } catch {
    // The stream below ends too, and says so.
  } finally {
    isSending = false;
  }
}

screen.onData(text => { waiting += text; send(); });
screen.onResize(now => { size = now; send(); });
new ResizeObserver(() => { if (!$('screen').hidden) fit.fit(); }).observe($('screen'));

$('open').onsubmit = async event => {
  event.preventDefault();
  const button = event.target.querySelector('button');
  button.disabled = true;
  $('problem').textContent = '';
  const token = $('token').value;
  $('open').hidden = true;
  $('screen').hidden = $('bar').hidden = false;
  fit.fit();
  stop = new AbortController();
  try {
    const response = await post('', { token, rows: screen.rows, columns: screen.cols }, stop.signal);
    if (!response.ok) {
      const text = response.status === 401 ? 'You are signed out. Sign in on the dashboard first.' : (await response.json().catch(() => ({}))).message ?? 'The terminal could not be opened.';
      $('open').hidden = false;
      $('screen').hidden = $('bar').hidden = true;
      $('problem').textContent = text;
      return;
    }
    $('token').value = '';
    screen.reset();
    id = response.headers.get('X-Terminal');
    waiting = '';
    $('state').textContent = `Open as ${document.body.dataset.account}`;
    $('close').textContent = 'Close';
    screen.focus();
    const reader = response.body.getReader();
    for (let part = await reader.read(); !part.done; part = await reader.read()) await new Promise(done => screen.write(part.value, done));
  } catch {
    // Closed here, or the connection is gone.
  } finally {
    button.disabled = false;
    if (id) {
      id = null;
      $('state').textContent = 'The terminal is closed.';
      $('close').textContent = 'Open again';
    }
  }
};

$('close').onclick = () => {
  if (id) return stop.abort();
  $('open').hidden = false;
  $('screen').hidden = $('bar').hidden = true;
  $('token').focus();
};

addEventListener('beforeunload', event => { if (id) event.preventDefault(); });
