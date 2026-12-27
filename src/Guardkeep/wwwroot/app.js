'use strict';
const $ = id => document.getElementById(id);
const product = document.title;
const stateText = {
  queued: 'Waiting to be investigated', investigating: 'Investigating…', waitingForApproval: 'Waiting for your approval',
  verifying: 'Checking whether it helped', needsYou: 'Needs you', answered: 'Answered', resolved: 'Resolved',
};
const stateClass = { waitingForApproval: 'warn', needsYou: 'warn', resolved: 'good' };
const proposalText = { running: 'Running…', succeeded: 'Done', failed: 'Failed', declined: 'Declined', expired: 'No longer needed' };
const waits = i => (i.state === 'waitingForApproval' || i.state === 'needsYou') && !i.isSilent;
const isOpen = i => i.state !== 'resolved' && i.state !== 'answered';

// The same page is the app on a phone, where phone.js sets this. There one can look, ask, and decide on proposals, and nothing else exists.
let phone = null;
const isPhone = document.body.classList.contains('phone');

let timer = 0, turn = 0, fleet = null, state = null;
// Where the person is. The address holds it after the #, so a reload and the back button work: server/tab, and the open investigation.
let at = { server: '', tab: 'overview', of: '', incident: '' };

// All text goes in through textContent: logs and file names can contain anything.
function el(tag, attributes = {}, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes)) {
    if (name === 'onclick') node.addEventListener('click', value);
    else if (value !== undefined && value !== null && value !== false) node.setAttribute(name, value === true ? '' : value);
  }
  node.append(...children.flat(Infinity).filter(c => c !== null && c !== undefined && c !== false));
  return node;
}

// Builds a part of the page again only when its data changed, so that opened details and the focus stay.
function show(id, data, build) {
  const node = $(id), key = JSON.stringify(data) ?? '';
  if (node.dataset.key === key) return false;
  node.dataset.key = key;
  const focused = node.contains(document.activeElement) ? document.activeElement.dataset.k : undefined;
  node.replaceChildren(...[build()].flat(Infinity).filter(c => c !== null && c !== undefined && c !== false));
  if (focused) [...node.querySelectorAll('[data-k]')].find(n => n.dataset.k === focused)?.focus();
  return true;
}

// What the LLM wrote: paragraphs, lists and `names`, some models also 'sudo commands', **bold** and blocks of code. Everything else stays text, so no
// link, picture or script can come out of a log that it read.
function prose(text) {
  const inline = line => line.split(/(`[^`]+`|\*\*[^*]+\*\*|'sudo [^'\n]+')/).filter(p => p !== '').map(p =>
    p.length > 2 && (p.startsWith('`') && p.endsWith('`') || p.startsWith("'sudo ")) ? el('code', {}, p.slice(1, -1)) : p.length > 4 && p.startsWith('**') && p.endsWith('**') ? el('b', {}, p.slice(2, -2)) : p);
  const parts = [];
  let list = null, lines = [], code = null;
  const flush = () => { if (lines.length > 0) parts.push(el('p', {}, ...inline(lines.join('\n')))); lines = []; };
  for (const line of text.replaceAll('\r', '').split('\n')) {
    if (line.trim().startsWith('```')) {
      if (code === null) { flush(); list = null; code = []; } else { parts.push(el('pre', {}, code.join('\n'))); code = null; }
      continue;
    }
    if (code !== null) { code.push(line); continue; }
    const item = /^\s*(?:[-*•]|(\d+)[.)])\s+(.*)$/.exec(line);
    if (item) {
      flush();
      const kind = item[1] ? 'OL' : 'UL';
      if (list?.tagName !== kind) parts.push(list = el(kind, item[1] ? { start: item[1] } : {}));
      list.append(el('li', {}, ...inline(item[2])));
      continue;
    }
    if (line.trim() === '') { flush(); continue; }
    if (list !== null && lines.length === 0 && /^\s/.test(line)) { list.lastChild.append('\n', ...inline(line.trim())); continue; }
    list = null;
    lines.push(line.replace(/^#+\s+/, ''));
  }
  if (code !== null) parts.push(el('pre', {}, code.join('\n')));
  flush();
  return el('div', { class: 'prose' }, ...parts);
}

function command(text) {
  const line = el('code', {}, text);
  return el('div', { class: 'command' }, line, el('button', { type: 'button', onclick: async e => {
    const button = e.target;
    try {
      await navigator.clipboard.writeText(text);
      button.textContent = 'Copied';
    } catch {
      // Some browsers do not allow it, or only on https and on this computer. The old way needs a selection.
      getSelection().selectAllChildren(line);
      button.textContent = document.execCommand('copy') ? 'Copied' : 'Press Ctrl+C';
    }
    setTimeout(() => { button.textContent = 'Copy'; }, 2000);
  } }, 'Copy'));
}

/** @param {Node[]} fixes What waits for approval, right below the answer. */
function diagnosis(d, fixes) {
  const steps = d.steps ?? [];
  return el('div', { class: 'answer' }, el('div', { class: 'summary' }, prose(d.summary)), ...fixes,
    steps.length > 0 ? el('section', {}, el('h3', {}, 'What to do'), el('ol', {}, steps.map(s => el('li', {}, prose(s.text), s.command ? command(s.command) : null))),
      steps.some(s => s.command) ? el('p', { class: 'quiet' }, `The AI wrote these commands and ${product} does not run them. Read each one before you do.`) : null) : null,
    d.cause ? el('section', {}, el('h3', {}, 'Why'), prose(d.cause)) : null);
}

// Addresses and requests.

const link = (server, tab = 'overview', of = '', incident = '') => '#' + [server, tab, ...(incident ? [of, incident] : [])].map(encodeURIComponent).join('/');
const linkTo = (of, incident) => link(at.server, at.tab, of, incident);

function readAddress() {
  const [server = '', tab = 'overview', of = '', incident = ''] = location.hash.slice(1).split('/').map(p => { try { return decodeURIComponent(p); } catch { return ''; } });
  const known = fleet.servers.some(s => s.name === server) || (fleet.isHub && server === 'fleet');
  at = { server: known ? server : fleet.isHub ? 'fleet' : 'local', tab: known && tab in tabs && server !== 'fleet' ? tab : 'overview', of, incident };
}

async function call(path, body) {
  const response = await fetch('/api' + path, body === undefined ? {} : {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
  });
  if (response.status === 401 && path !== '/login' && !path.startsWith('/phone/')) { showLogin(); throw new Error('Signed out'); }
  return response;
}

const on = (server, path) => `/servers/${encodeURIComponent(server)}${path}`;
const cardOf = name => fleet.servers.find(s => s.name === name);
const isManaged = name => name === 'fleet' || cardOf(name)?.managed === true;
const mayChange = card => card.managed && !isPhone;
const labelOf = s => s.name === 'local' ? s.machine ?? 'This server' : s.name;
const message = async response => (await response.json().catch(() => ({}))).message ?? 'That did not work. The service log has the details.';

async function act(event, server, path, text) {
  const button = event.currentTarget;
  button.disabled = true;
  try {
    if (phone && path.includes('/proposals/')) return await phone.decide(server, path);
    const response = await call(on(server, path), text === undefined ? {} : { text });
    if (!response.ok) alert(response.status === 409 ? (path.endsWith('/run') ? 'The last run is not finished yet.' : 'That is not waiting any more.') : await message(response));
    if (path.endsWith('/run') && response.ok) location.hash = linkTo(server, (await response.json()).id);
  } finally {
    button.disabled = false;
    refresh();
  }
}

function showLogin() {
  // In the viewer, the address begins with the name that the person gave the server.
  if (location.hostname.endsWith('.localhost')) $('login-title').textContent = $('login-server').textContent = location.hostname.slice(0, -'.localhost'.length);
  clearTimeout(timer);
  turn++;
  $('app').hidden = true;
  $('login').hidden = false;
  if (phone) return phone.showLogin();
  $('token').focus();
}

let loaded = '';

async function refresh() {
  clearTimeout(timer);
  // A slow answer for the page before must not replace this one.
  const mine = ++turn;
  try {
    const list = await call('/servers');
    if (!list.ok) throw new Error(list.status);
    const news = await list.json();
    if (mine !== turn) return;
    // After an update, this page is the old one. A person who is writing something finishes that first.
    const isNow = news.servers[0].version;
    if (loaded && isNow && loaded !== isNow && !document.querySelector('dialog[open]') && ![...document.querySelectorAll('#app input, #app textarea')].some(i => i.value && i.type !== 'checkbox')) return location.reload();
    loaded ||= isNow;
    fleet = news;
    readAddress();
    const response = await call(on(at.server, '/state'));
    const read = response.ok ? await response.json() : null;
    if (mine !== turn) return;
    if (read === null && cardOf(at.server)?.online !== false) throw new Error(response.status);
    // An older server, or one where it is switched off, has none.
    if (at.tab === 'changes' && !read?.hasTimeline) at.tab = 'overview';
    if (!week.plan && !isPhone && (at.server === 'fleet' || (at.tab === 'messages' && !fleet.isHub))) {
      const plan = await call('/week/plan');
      if (plan.ok) week.plan = await plan.json();
    }
    if (!pages && !isPhone && (at.server === 'fleet' || (at.tab === 'messages' && !fleet.isHub))) await readPages();
    const isLong = at.tab === 'overview' && period !== 'hour' && read?.hasTrends === true;
    let measured = isLong && trends?.server === at.server && Date.now() - trends.read < 5 * 60000 ? trends : null;
    if (isLong && !measured) {
      const answer = await call(on(at.server, '/trends'));
      if (answer.ok) measured = { server: at.server, read: Date.now(), hours: await answer.json() };
    }
    const changed = at.tab === 'changes' ? await call(on(at.server, '/timeline')) : null;
    const known = changed?.ok ? await changed.json() : null;
    if (mine !== turn) return;
    [state, timeline, trends] = [read, known, measured];
    $('login').hidden = true;
    $('app').hidden = false;
    $('offline').hidden = true;
    showPage();
    await showPanel(mine);
  } catch {
    if (mine !== turn) return;
    if ($('app').hidden) return showLogin();
    $('offline').hidden = false;
  }
  timer = setTimeout(refresh, 3000);
}

// Words and numbers.

const time = value => new Date(value).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
const percent = value => `${Math.round(value)}%`;
const size = bytes => bytes >= 2 ** 40 ? `${(bytes / 2 ** 40).toFixed(1)} TB` : bytes >= 2 ** 30 ? `${(bytes / 2 ** 30).toFixed(bytes >= 2 ** 34 ? 0 : 1)} GB` : bytes >= 2 ** 20 ? `${(bytes / 2 ** 20).toFixed(1)} MB` : `${Math.round(bytes / 1024)} KB`;
const speed = bytes => `${size(bytes)}/s`;
const count = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
function since(value) {
  const minutes = Math.max(0, Math.round((Date.now() - new Date(value)) / 60000));
  return minutes < 1 ? 'now' : minutes < 60 ? `${minutes} min ago` : minutes < 48 * 60 ? `${Math.round(minutes / 60)} h ago` : `${Math.round(minutes / 1440)} days ago`;
}

function health(s) {
  if (!s.online) return { dot: 'bad', text: s.version ? `offline, last seen ${since(s.lastSeen)}` : 'not connected yet' };
  if (s.waiting > 0) return { dot: 'warn', text: s.waiting === 1 ? '1 problem needs you' : `${s.waiting} problems need you` };
  return { dot: 'good', text: s.open > 0 ? count(s.open, 'open problem') : 'all fine' };
}

const dot = kind => el('span', { class: `dot ${kind}`, 'aria-hidden': 'true' });

// Pictures.

function meter(value) {
  const fill = el('i');
  fill.style.width = `${Math.min(100, Math.max(0, value))}%`;
  return el('span', { class: `meter ${value >= 95 ? 'bad' : value >= 85 ? 'warn' : ''}` }, fill);
}

function drawing(lines, top, kind) {
  const ns = 'http://www.w3.org/2000/svg', svg = document.createElementNS(ns, 'svg');
  for (const [name, value] of [['viewBox', '0 0 100 100'], ['preserveAspectRatio', 'none'], ['aria-hidden', 'true'], ['class', kind]]) svg.setAttribute(name, value);
  for (const { values, name } of lines) {
    // A line has a gap where nothing was measured.
    const line = document.createElementNS(ns, 'path');
    line.setAttribute('d', values.map((v, i) => v == null ? '' : `${values[i - 1] == null ? 'M' : 'L'}${(i / Math.max(1, values.length - 1) * 100).toFixed(2)},${(100 - Math.min(v, top) / top * 100).toFixed(2)}`).join('') || 'M0,0');
    line.setAttribute('class', name);
    line.setAttribute('vector-effect', 'non-scaling-stroke');
    if (kind === 'trend') { line.setAttribute('fill', 'none'); line.setAttribute('stroke', 'currentColor'); line.setAttribute('stroke-width', '1.5'); }
    svg.append(line);
  }
  return svg;
}

/** Lines over time on one scale. Pointing at them shows the values of that moment. A long time is shown with days. */
function chart(title, lines, times, top, format, isLong = false) {
  const text = v => v == null ? 'not measured' : format(v), last = l => l.values.findLast(v => v != null);
  const plot = el('div', { class: 'plot' }, [1, .5, 0].map(part => {
    const grid = el('div', { class: 'grid' }, el('span', {}, format(top * part)));
    grid.style.top = `${100 - part * 100}%`;
    return grid;
  }), drawing(lines, top, 'lines'));
  const cross = el('div', { class: 'cross', hidden: true }), tip = el('div', { class: 'tip', hidden: true });
  plot.append(cross, tip);
  plot.addEventListener('pointermove', e => {
    const box = plot.getBoundingClientRect();
    const i = Math.round(Math.min(1, Math.max(0, (e.clientX - box.left) / box.width)) * (times.length - 1)), x = i / Math.max(1, times.length - 1);
    cross.hidden = tip.hidden = false;
    cross.style.left = `${x * 100}%`;
    tip.style.left = x < .5 ? `calc(${x * 100}% + 8px)` : 'auto';
    tip.style.right = x < .5 ? 'auto' : `calc(${100 - x * 100}% + 8px)`;
    tip.replaceChildren(el('b', {}, isLong ? new Date(times[i]).toLocaleString([], { weekday: 'short', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }) : new Date(times[i]).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })),
      ...lines.map(l => el('span', { class: `key ${l.name}` }, `${l.label} ${text(l.values[i])}${l.highest?.[i] == null ? '' : `, highest ${format(l.highest[i])}`}`)));
  });
  plot.addEventListener('pointerleave', () => { cross.hidden = tip.hidden = true; });
  const clock = t => new Date(t).toLocaleString([], isLong ? { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' } : { hour: '2-digit', minute: '2-digit' });
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, title), el('div', { class: 'legend' }, lines.map(l => el('span', { class: `key ${l.name}` }, `${l.label} ${text(last(l))}`)))),
    el('div', { class: 'chart', role: 'img', 'aria-label': `${title} since ${clock(times[0])}. ${lines.map(l => `${l.label}: now ${text(last(l))}, highest ${format(Math.max(...l.values))}`).join('. ')}` },
      plot, el('div', { class: 'span' }, el('span', {}, clock(times[0])), el('span', {}, clock(times.at(-1))))));
}

// The frame.

const isGrouped = () => fleet.servers.some(s => s.group);
/** The servers under the names of their groups. Those without one come last. */
function inGroups() {
  const names = [...new Set(fleet.servers.map(s => s.group ?? ''))].sort((a, b) => (a === '') - (b === '') || a.localeCompare(b));
  return names.map(n => [n, fleet.servers.filter(s => (s.group ?? '') === n)]);
}

const tabs = { overview: 'Overview', problems: 'Problems', changes: 'Changes', tasks: 'Tasks', watched: 'Watched', messages: 'Messages', safety: 'Safety' };

function showPage() {
  const card = cardOf(at.server), all = at.server === 'fleet';
  const waiting = fleet.waiting + fleet.servers.reduce((sum, s) => sum + s.waiting, 0);
  const title = all ? 'All servers' : labelOf(card);
  document.title = `${waiting > 0 ? `(${waiting}) ` : ''}${title} · ${product}`;
  $('top-title').textContent = title;
  $('top-waiting').className = waiting > 0 ? 'count' : '';
  $('top-waiting').textContent = waiting > 0 ? waiting : '';
  $('version').textContent = fleet.servers[0].version ? `Version ${fleet.servers[0].version}` : '';
  show('side-list', [at.server, fleet.isHub, fleet.waiting, fleet.servers.map(s => [s.name, s.machine, s.online, s.waiting, s.group])], () => [
    fleet.isHub ? el('a', { class: 'place', href: link('fleet'), 'data-k': 'fleet', 'aria-current': all ? 'page' : null }, dot(fleet.waiting > 0 ? 'warn' : ''), el('span', {}, 'All servers'), fleet.waiting > 0 ? el('span', { class: 'count' }, fleet.waiting) : null) : null,
    inGroups().map(([group, servers]) => [fleet.isHub ? el('h2', {}, group || (isGrouped() ? 'Other servers' : 'Servers')) : null, servers.map(s => el('a', { class: 'place', href: link(s.name), 'data-k': s.name, 'aria-current': s.name === at.server ? 'page' : null }, dot(health(s).dot), el('span', {}, labelOf(s)),
      s.online ? null : el('span', { class: 'quiet' }, 'offline'), s.waiting > 0 ? el('span', { class: 'count', title: health(s).text }, s.waiting) : null))]),
    fleet.isHub && !isPhone ? el('button', { class: 'plain', onclick: addServer }, 'Add a server') : null]);

  $('helper-problem').hidden = !state?.helperProblem;
  $('helper-problem').textContent = state?.helperProblem ? `${state.helperProblem} Checks and actions do not work until this is solved.` : '';
  $('blocking-problem').hidden = !state?.isBlockingBroken;
  $('blocking-problem').textContent = state?.isBlockingBroken ? state.blockingProblem : '';
  $('update-notice').hidden = !state?.updateNotice;
  $('update-notice').textContent = state?.updateNotice ?? '';
  $('ask-form').hidden = state === null || !isManaged(at.server) || !(all || at.tab === 'overview' || at.tab === 'problems');
  $('ask').placeholder = all ? 'Ask about all servers, for example: is anything wrong anywhere?' : `Ask about ${title}, for example: why is the website slow?`;
  $('ask-label').textContent = all ? 'Ask about all servers' : `Ask about ${title}`;

  if (all) {
    show('head', 'fleet', () => [el('h1', {}, 'All servers'), isPhone ? null : el('button', { onclick: addServer, 'data-k': 'add' }, 'Add a server')]);
    show('tabs', '', () => []);
    return showFleet();
  }

  show('head', [card.name, health(card), card.os, card.version, card.upSince, state?.dryRun, state?.llm, card.managed, fleet.servers[0].version, fleet.terminal], () => [
    el('div', {}, el('h1', {}, title), el('p', {}, dot(health(card).dot), ' ', health(card).text),
      el('p', { class: 'quiet' }, [card.name === 'local' && fleet.isHub ? 'Hub' : null, card.os || card.system, card.upSince ? `started ${since(card.upSince)}` : null, state?.llm ? `AI: ${state.llm}` : null,
        !card.version ? null : card.version === fleet.servers[0].version ? null : `version ${card.version}, the hub has ${fleet.servers[0].version}`].filter(Boolean).join(' · ')),
      state?.dryRun ? el('p', { class: 'warn' }, 'Dry run: nothing is changed.') : null,
      card.managed ? null : el('p', { class: 'quiet' }, 'The hub may look at this server but not act. To change that, run on the server the command with which it joined the hub again, with ', el('code', {}, card.system === 'Windows' ? '-Manage' : '--manage'), ' at the end. Nothing has to be added here again.')),
    card.name === 'local' && fleet.terminal ? el('a', { href: '/terminal', target: '_blank', rel: 'noopener', 'data-k': 'terminal' }, 'Terminal') : null]);
  const waitingHere = card.waiting;
  show('tabs', [at.server, at.tab, state === null, waitingHere, state?.hasTimeline], () => state === null ? [] : Object.entries(tabs).filter(([id]) => id !== 'changes' || state.hasTimeline).map(([id, name]) => el('a', { href: link(at.server, id), 'data-k': id, 'aria-current': id === at.tab ? 'page' : null }, name, id === 'problems' && waitingHere > 0 ? [' ', el('span', { class: 'count' }, waitingHere)] : null)));
  if (state === null) return show('content', ['away', card.name, card.problem], () => el('section', { class: 'card' }, el('h2', {}, 'No connection to this server'), el('p', {}, card.problem || 'It appears here again as soon as it is connected.'), isPhone ? null : removal(card)));
  ({ overview: showOverview, problems: showProblems, changes: showChanges, tasks: showTasks, watched: showWatched, messages: showMessages, safety: showSafety })[at.tab](card);
}

// All servers.

function showFleet() {
  const online = fleet.servers.filter(s => s.online && s.memory > 0);
  const worst = key => online.reduce((most, s) => most === null || s[key] > most[key] ? s : most, null);
  const figure = (label, key) => { const s = worst(key); return s === null ? null : el('div', {}, el('span', { class: 'quiet' }, label), el('b', {}, percent(s[key])), el('span', { class: 'quiet' }, labelOf(s))); };
  const open = [...state.incidents.filter(isOpen).map(i => ({ ...i, of: 'fleet' })), ...fleet.servers.flatMap(s => (s.problems ?? []).map(i => ({ ...i, of: s.name })))];
  open.sort((a, b) => waits(b) - waits(a) || new Date(b.openedAt ?? 0) - new Date(a.openedAt ?? 0));
  const waiting = open.filter(waits).length;
  const sites = fleet.servers.flatMap(s => s.outside.map(w => ({ ...w, server: labelOf(s) })));
  const asked = state.incidents.filter(i => !isOpen(i)).slice(0, 8);

  show('content', [at, fleet.servers.map(s => ({ ...s, lastSeen: s.online ? 0 : s.lastSeen })), fleet.updates, state.incidents, week, pages, Math.floor(Date.now() / 60000)], () => [
    el('div', { class: 'figures' },
      el('div', {}, el('span', { class: 'quiet' }, 'Connected'), el('b', { class: fleet.servers.every(s => s.online) ? '' : 'bad' }, `${fleet.servers.filter(s => s.online).length} of ${fleet.servers.length}`), el('span', { class: 'quiet' }, 'servers')),
      el('div', {}, el('span', { class: 'quiet' }, 'Needs you'), el('b', { class: waiting > 0 ? 'warn' : '' }, waiting), el('span', { class: 'quiet' }, count(open.length, 'open problem'))),
      figure('Highest CPU', 'cpu'), figure('Highest memory', 'memory'), figure('Fullest disk', 'fullestDisk')),
    open.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, waiting > 0 ? 'Needs you' : 'Open problems'), problems(open.slice(0, 12), true)),
    el('section', { class: 'card servers', 'aria-label': 'Servers' },
      el('div', { class: 'server names', 'aria-hidden': 'true' }, ['Server', 'CPU', 'Memory', 'Fullest disk', 'Network', 'CPU, last hour'].map(n => el('span', {}, n))),
      inGroups().map(([group, servers]) => [isGrouped() ? el('h3', { class: 'group' }, group || 'Other servers') : null, servers.map(serverLine)]),
      isPhone ? null : el('div', { class: 'foot' }, el('button', { class: 'small', 'data-k': 'groups', onclick: editGroups }, isGrouped() ? 'Change groups' : 'Put servers in groups'))),
    tokensCard(fleet.servers),
    updatesCard(fleet.updates),
    isPhone ? null : weekCard(),
    isPhone ? null : statusCard(),
    sites.length === 0 && asked.length === 0 ? null : el('div', { class: 'pair' },
      sites.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'Websites, visited from the hub'), el('ul', { class: 'items' }, sites.map(w => el('li', {},
        el('span', {}, w.name, el('span', { class: 'quiet' }, ` on ${w.server}${w.note ? `. ${w.note}` : ''}`)), el('b', { class: w.isUp === null ? 'quiet' : w.isUp ? 'good' : 'bad' }, w.isUp === null ? 'not checked' : w.isUp ? `${w.latencyMs} ms` : 'down'))))),
      asked.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'Earlier questions'), problems(asked.map(i => ({ ...i, of: 'fleet' })), false)))]);
}

// Groups, and the pages for customers.

function editGroups() {
  $('groups-error').textContent = '';
  $('group-names').replaceChildren(...[...new Set(fleet.servers.map(s => s.group).filter(Boolean))].map(g => el('option', { value: g })));
  $('groups-list').replaceChildren(...fleet.servers.flatMap((s, i) => [el('label', { for: `group-${i}` }, labelOf(s)), el('input', { id: `group-${i}`, 'data-server': s.name, value: s.group ?? '', list: 'group-names', maxlength: 40, autocomplete: 'off', placeholder: 'No group' })]));
  $('groups').showModal();
}

let pages = null;
/** The page in the dialog. Null: a new one. */
let editedPage = null;

async function readPages() {
  const answer = await call('/status');
  if (answer.ok) pages = await answer.json();
}

const pageAddress = p => `${pages.address || location.origin}/status/${p.id}`;

function statusCard() {
  if (!pages) return null;
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Status pages'), pages.choices.length === 0 ? null : el('button', { class: 'small', 'data-k': 'status new', onclick: () => editPage(null) }, 'Add a page')),
    el('p', { class: 'quiet' }, pages.choices.length === 0 ? 'A page for customers that shows whether their websites work. It needs a watched website first.' : 'For customers: whether their websites work, now and in the last 30 days. Whoever has the address sees the page without signing in.'),
    pages.pages.length === 0 ? null : [el('ul', { class: 'items wrap' }, pages.pages.map(p => el('li', {},
      el('span', {}, el('a', { href: pageAddress(p), target: '_blank', rel: 'noopener noreferrer' }, p.title), el('span', { class: 'quiet' }, ` ${count(p.sites.length, 'website')}${p.note ? ', with a note' : ''}`)),
      el('div', { class: 'row' }, el('button', { class: 'small', 'data-k': `copy ${p.id}`, onclick: e => copyAddress(e.currentTarget, p) }, 'Copy address'), el('button', { class: 'small', 'data-k': `page ${p.id}`, onclick: () => editPage(p) }, 'Change'))))),
      pages.address ? null : el('p', { class: 'quiet' }, 'Customers cannot reach these addresses yet. docs/install.md, "Status pages for customers", shows how to open only them to the internet.')]);
}

async function copyAddress(button, page) {
  try {
    await navigator.clipboard.writeText(pageAddress(page));
    button.textContent = 'Copied';
  } catch { prompt('The address of the page:', pageAddress(page)); }
}

function editPage(page) {
  editedPage = page?.id ?? null;
  $('page-heading').textContent = page ? 'Change the status page' : 'Add a status page';
  $('page-title').value = page?.title ?? '';
  $('page-note').value = page?.note ?? '';
  $('page-error').textContent = '';
  $('page-remove').hidden = !page;
  const chosen = page?.sites ?? [], isOn = c => chosen.find(s => s.server === c.server && s.site === c.site);
  // One that is gone from its server can stay on the page.
  const all = [...pages.choices, ...chosen.filter(s => !pages.choices.some(c => c.server === s.server && c.site === s.site))];
  $('page-sites').replaceChildren(...all.map((c, i) => {
    const card = cardOf(c.server), name = el('input', { value: isOn(c)?.label ?? c.site, maxlength: 80, 'aria-label': `Name of ${c.site} for visitors`, autocomplete: 'off' });
    return el('div', { class: 'site', 'data-server': c.server, 'data-site': c.site }, el('label', { class: 'choice', for: `site-${i}` }, el('input', { id: `site-${i}`, type: 'checkbox', checked: Boolean(isOn(c)) }), el('span', {}, c.site, fleet.isHub ? el('span', { class: 'quiet' }, ` ${card ? labelOf(card) : c.server}${card?.group ? `, ${card.group}` : ''}`) : null)), name);
  }));
  $('status-page').showModal();
}

// The weekly summary. It is asked for when somebody opens it, because every server has to look through its week.
let week = { plan: null, servers: null, busy: false, note: '' };
const weekdays = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
const weekClass = { needsYou: 'warn', disk: 'warn', website: 'warn' };
const capital = word => word[0].toUpperCase() + word.slice(1);

async function changeWeek(change) {
  week = { ...week, busy: true, note: '' };
  refresh();
  try {
    week.note = await change() ?? '';
  } catch { week.note = 'That did not work.'; }
  week = { ...week, busy: false };
  refresh();
}

const loadWeek = () => changeWeek(async () => {
  const answer = await call('/week');
  if (!answer.ok) return message(answer);
  week.servers = await answer.json();
});

const sendWeek = () => changeWeek(async () => {
  const answer = await call('/week/send', {});
  return answer.ok ? 'It is on its way.' : message(answer);
});

const planWeek = change => changeWeek(async () => {
  const answer = await call('/week/plan', { ...week.plan, ...change });
  if (!answer.ok) return message(answer);
  week.plan = null;
});

function weekCard() {
  if (!week.plan) return null;
  const { isOn, day, at: hour } = week.plan, field = id => ({ disabled: week.busy, 'data-k': id });
  const days = el('select', { ...field('week day'), 'aria-label': 'Day' }, weekdays.map(d => el('option', { value: d, selected: d === day }, capital(d))));
  const clock = el('input', { ...field('week time'), type: 'time', value: hour, 'aria-label': 'Time', required: true });
  days.addEventListener('change', () => planWeek({ day: days.value }));
  clock.addEventListener('change', () => { if (clock.value) planWeek({ at: clock.value }); });
  return el('section', { class: 'card week' }, el('div', { class: 'title' }, el('h2', {}, 'Weekly summary'), el('button', { ...field('week look'), class: 'small', onclick: week.servers ? () => { week.servers = null; refresh(); } : loadWeek }, week.servers ? 'Hide' : 'Show the last 7 days')),
    el('p', { class: 'quiet' }, `Problems, fixes, updates and what needs you, in one message a week${fleet.isHub ? ' about all servers' : ''}. No AI is used for it.`),
    el('div', { class: 'row' }, el('label', { class: 'choice' }, el('input', { ...field('week on'), type: 'checkbox', checked: isOn, onclick: () => planWeek({ isOn: !isOn }) }), 'Send it every'), days, clock, el('button', { ...field('week send'), class: 'small', onclick: sendWeek }, 'Send it now')),
    week.note ? el('p', { role: 'status' }, week.note) : null,
    week.servers ? el('ul', { class: 'items wrap' }, week.servers.map(s => el('li', {}, el('div', {}, el('b', {}, s.name), s.problem ? el('p', { class: 'warn' }, s.problem) : s.lines.length === 0 ? el('p', { class: 'quiet' }, 'Nothing happened.') : s.lines.map(l => el('p', { class: weekClass[l.kind] ?? 'quiet' }, l.text))), s.isFine ? el('span', { class: 'good' }, 'fine') : null))) : null);
}

const updateText = { waiting: 'waits for its turn', installing: 'installing…', watching: 'installed, now watched for new problems…', done: 'done', failed: 'stopped here', notStarted: 'not started' };
const updateClass = { installing: 'warn', watching: 'warn', done: 'good', failed: 'bad' };

function updatesCard(run) {
  const busy = run && !run.finishedAt, name = s => cardOf(s.name) ? labelOf(cardOf(s.name)) : s.name;
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Security updates'),
    isPhone ? null : busy ? el('button', { class: 'small', 'data-k': 'updates', disabled: run.isStopping, onclick: stopUpdates }, run.isStopping ? 'Stops after this server' : 'Stop after this server') : el('button', { class: 'small', 'data-k': 'updates', onclick: lookForUpdates }, 'Look for updates')),
    run ? [el('p', { class: 'quiet' }, busy ? `Started ${time(run.startedAt)}` : `Last time: ${time(run.finishedAt)}`),
      el('ul', { class: 'items wrap' }, run.servers.map(s => el('li', {}, el('span', {}, el('b', {}, name(s)), s.text ? el('p', { class: 'quiet' }, s.text) : null), el('span', { class: updateClass[s.step] ?? 'quiet' }, updateText[s.step]))))]
      : el('p', { class: 'quiet' }, 'Install them on several servers, one after the other, after you have seen what each would install.'));
}

function serverLine(s) {
  const value = (label, v, more) => el('span', { class: 'value' }, el('span', { class: 'label' }, label), percent(v), more ? el('small', {}, more) : null, meter(v));
  const notes = [s.updateNotice, s.online && s.version !== fleet.servers[0].version && s.version ? `version ${s.version}, the hub has ${fleet.servers[0].version}` : null].filter(Boolean);
  return el('a', { class: 'server', href: link(s.name), 'data-k': `line ${s.name}` },
    el('span', { class: 'who' }, dot(health(s).dot), el('span', {}, el('b', {}, labelOf(s)), el('span', { class: 'quiet' }, health(s).text), notes.map(n => el('span', { class: 'warn quiet' }, n)))),
    !s.online || !(s.memory > 0) ? el('span', { class: 'away quiet' }, s.online ? 'No measurements yet' : s.problem || 'No connection') : [
      value('CPU', s.cpu), value('Memory', s.memory), value('Disk', s.fullestDisk, s.diskFree > 0 ? `${size(s.diskFree)} free` : null),
      el('span', { class: 'net' }, s.networkIn == null ? null : [el('span', {}, `↓ ${speed(s.networkIn)}`), el('span', {}, `↑ ${speed(s.networkOut)}`)]),
      (s.trend ?? []).length > 1 ? drawing([{ values: s.trend, name: '' }], 100, 'trend') : el('span')]);
}

/** @param {boolean} named Whether each line says its server. */
function problems(list, named, some = []) {
  return el('ul', { class: 'items' }, list.map(i => el('li', {}, el('a', { class: 'problem', href: linkTo(i.of, i.id), 'data-k': `${i.of} ${i.id}`, 'aria-current': String(i.id === at.incident) },
    dot(waits(i) ? 'warn' : i.state === 'resolved' ? 'good' : ''),
    el('span', {}, el('b', {}, i.title), el('span', { class: waits(i) ? 'warn' : 'quiet' }, i.state === 'resolved' && i.isQuietNow ? 'The attacker is quiet' : i.state === 'resolved' && i.isIgnored ? 'Ignored' : stateText[i.state]),
      el('span', { class: 'quiet' }, [named ? (i.of === 'fleet' ? 'all servers' : labelOf(cardOf(i.of))) : null, i.openedAt ? since(i.openedAt) : null, i.isCollected ? 'in the daily summary' : i.isSilent ? 'no messages' : null].filter(Boolean).map(t => ` · ${t}`).join('')))),
    some.includes(i) ? el('button', { class: 'small', 'data-k': `ignore ${i.id}`, onclick: e => ignore(e, i.of, [i]) }, 'Ignore') : null)));
}

// One server.

// The charts of the overview. The last hour comes with the page, and the longer times only when somebody wants to see them.
const periods = { hour: ['Last hour'], day: ['24 hours', 24], week: ['7 days', 7 * 24], month: ['30 days', 30 * 24] };
let period = 'hour', trends = null;

function choosePeriod() {
  return el('div', { class: 'periods', role: 'group', 'aria-label': 'Time of the charts' }, Object.entries(periods).map(([id, [name]]) =>
    el('button', { class: 'plain', 'data-k': `period ${id}`, 'aria-pressed': String(id === period), onclick: () => { period = id; refresh(); } }, name)));
}

/** One value for each hour, also for those in which the server was off. */
function longCharts(hours) {
  const HOUR = 36e5, end = Math.floor(Date.now() / HOUR) * HOUR, known = new Map(hours.map(h => [Date.parse(h.at), h]));
  const first = Math.max(end - (periods[period][1] - 1) * HOUR, Date.parse(hours[0]?.at ?? '') || end);
  const times = Array.from({ length: Math.round((end - first) / HOUR) + 1 }, (_, i) => first + i * HOUR), rows = times.map(t => known.get(t));
  const shown = rows.filter(Boolean);
  if (shown.length < 2) return el('section', { class: 'card' }, el('p', { class: 'quiet' }, 'There is not enough to show yet. One value is kept for each hour, from now on.'));
  const values = pick => rows.map(r => r ? pick(r) ?? null : null);
  const newest = shown.at(-1), full = d => d.usedBytes / d.totalBytes * 100;
  // Four lines can be told apart. The others are in the figures above.
  const disks = Object.keys(newest.disks).sort((a, b) => full(newest.disks[b]) - full(newest.disks[a])).slice(0, 4).sort();
  const sites = Object.keys(newest.websites).map(name => {
    const all = shown.map(r => r.websites[name]).filter(Boolean), checks = all.reduce((sum, s) => sum + s.checks, 0), up = all.reduce((sum, s) => sum + s.up, 0);
    return { name, up: up / checks, ms: up > 0 ? all.reduce((sum, s) => sum + s.ms * s.up, 0) / up : null };
  });
  return [el('div', { class: 'pair' },
    chart('CPU and memory', [{ name: 'cpu', label: 'CPU', values: values(r => r.cpu), highest: values(r => r.highestCpu) }, { name: 'memory', label: 'Memory', values: values(r => r.memory) }], times, 100, percent, true),
    chart('Network', [{ name: 'in', label: 'In', values: values(r => r.networkIn) }, { name: 'out', label: 'Out', values: values(r => r.networkOut) }], times, Math.max(1024, ...shown.flatMap(r => [r.networkIn, r.networkOut])), speed, true),
    disks.length === 0 ? null : chart(disks.length === 1 ? 'Disk' : 'Disks', disks.map((d, i) => ({ name: ['cpu', 'memory', 'in', 'out'][i], label: d, values: values(r => r.disks[d] ? full(r.disks[d]) : null) })), times, 100, percent, true),
    sites.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'Websites in this time'), el('ul', { class: 'states' }, sites.map(s => el('li', {}, el('span', {}, s.name),
      el('span', { class: s.up >= .999 ? 'good' : s.up >= .99 ? 'warn' : 'bad' }, `${s.up === 1 ? 'always up' : `up ${(Math.floor(s.up * 1e4) / 100).toFixed(2)}%`}${s.ms == null ? '' : `, ${Math.round(s.ms)} ms`}`))))))];
}

function showOverview(card) {
  const now = state.now, open = state.incidents.filter(isOpen).map(i => ({ ...i, of: card.name }));
  show('content', [at, now, open, card.tokens, state.watched?.new, state.history.length, period, trends?.read, Math.floor(Date.now() / 60000)], () => {
    const openCard = open.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, open.some(waits) ? 'Needs you' : 'Open problems'), problems(open.slice(0, 8), false));
    if (!now) return [openCard, el('p', { class: 'quiet' }, 'The first measurements appear in a moment.')];
    const m = now.machine, times = state.history.map(h => h.at);
    const names = { notFound: 'not found', stoppedOnPurpose: 'stopped on purpose' };
    const watched = (now.watches ?? []).flatMap(w => [...w.findings.map(f => el('p', { class: 'warn' }, f.title)), ...w.lines.map(l => el('p', { class: 'quiet' }, l)), w.problem ? el('p', { class: 'warn' }, `${w.id} could not be read: ${w.problem}`) : null]).filter(Boolean);
    const choose = state.watched ? el('a', { class: 'quiet', href: link(card.name, 'watched'), 'data-k': 'choose' }, 'Choose what is watched') : null;
    const forecast = disk => (now.forecasts ?? []).filter(f => f.name === disk).map(f => el('p', { class: f.days <= 14 ? 'warn' : 'quiet' }, `Full in about ${count(Math.max(1, Math.round(f.days)), 'day')}`));
    const traffic = state.history.flatMap(h => [h.networkIn ?? 0, h.networkOut ?? 0]);
    return [
      openCard,
      state.watched?.new?.length > 0 ? newThings(card) : null,
      el('div', { class: 'figures' },
        el('div', {}, el('span', { class: 'quiet' }, 'CPU'), el('b', {}, percent(m.cpuPercent)), meter(m.cpuPercent)),
        el('div', {}, el('span', { class: 'quiet' }, 'Memory'), el('b', {}, percent(m.memoryPercent)), meter(m.memoryPercent), el('span', { class: 'quiet' }, `${size(m.memoryAvailableBytes)} of ${size(m.memoryTotalBytes)} free`)),
        m.disks.map(d => el('div', {}, el('span', { class: 'quiet' }, `Disk ${d.name}`), el('b', {}, percent(d.usedPercent)), meter(d.usedPercent), el('span', { class: 'quiet' }, `${size(d.freeBytes)} of ${size(d.totalBytes)} free`), forecast(d.name)))),
      state.hasTrends ? choosePeriod() : null,
      trends ? longCharts(trends.hours) : times.length < 2 ? null : el('div', { class: 'pair' },
        chart('CPU and memory', [{ name: 'cpu', label: 'CPU', values: state.history.map(h => h.cpu) }, { name: 'memory', label: 'Memory', values: state.history.map(h => h.memory) }], times, 100, percent),
        state.history[0].networkIn == null ? null : chart('Network', [{ name: 'in', label: 'In', values: state.history.map(h => h.networkIn) }, { name: 'out', label: 'Out', values: state.history.map(h => h.networkOut) }], times, Math.max(1024, ...traffic), speed)),
      now.services.length + now.websites.length === 0 ? (choose ? el('section', { class: 'card' }, el('p', { class: 'quiet' }, 'No service and no website is watched here yet. ', choose)) : null) : el('div', { class: 'pair' },
        now.services.length === 0 ? null : el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Services'), choose), el('ul', { class: 'states' }, now.services.map(s => el('li', {}, el('span', {}, s.name.replace(/^docker:/, '')), el('span', { class: s.state === 'running' ? 'good' : s.state === 'stoppedOnPurpose' ? 'warn' : 'bad' }, names[s.state] ?? s.state))))),
        now.websites.length === 0 ? null : el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Websites'), now.services.length === 0 ? choose : null), el('ul', { class: 'states' }, now.websites.map(w => el('li', {}, el('span', {}, w.name), el('span', { class: w.up ? 'good' : 'bad' }, w.up ? `${w.latencyMs} ms` : 'down')))))),
      watched.length === 0 ? null : el('section', { class: 'card lines' }, el('h2', {}, 'Also watched'), watched),
      tokensCard([card])];
  });
}

const canIgnore = i => i.canIgnore && ['needsYou', 'waitingForApproval', 'verifying'].includes(i.state);
const ignoring = 'Its proposals are declined. You are told again only if it goes away and comes back.';

function ignore(event, server, list) {
  if (confirm(list.length === 1 ? `Ignore "${list[0].title}"? ${ignoring}` : `Ignore all ${list.length} open problems of this server? Their proposals are declined. You are told of one again only if it goes away and comes back.`)) act(event, server, '/incidents/ignore', JSON.stringify(list.map(i => i.id)));
}

// What was over a week ago is only in the way.
const isLately = i => Date.now() - Date.parse(i.resolvedAt ?? i.openedAt) < 7 * 24 * 36e5;

function showProblems(card) {
  const list = state.incidents.map(i => ({ ...i, of: card.name })), open = list.filter(isOpen), closed = list.filter(i => !isOpen(i) && isLately(i));
  const may = mayChange(card), some = may ? open.filter(canIgnore) : [], done = may ? closed.filter(i => i.canIgnore) : [];
  show('content', [at, list, state.memory, recall.server === card.name ? recall.found : null, mayChange(card), Math.floor(Date.now() / 60000)], () => [
    el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Open'), some.length > 1 ? el('button', { class: 'small', 'data-k': 'ignore-all', onclick: e => ignore(e, card.name, some) }, 'Ignore all') : null), open.length === 0 ? el('p', { class: 'quiet' }, 'Nothing is open. When a rule finds a problem, it appears here.') : problems(open, false, some)),
    closed.length === 0 ? null : el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Done'), done.length > 0 ? el('button', { class: 'small', 'data-k': 'clear-done', onclick: e => act(e, card.name, '/incidents/hide', JSON.stringify(list.filter(i => !isOpen(i)).map(i => i.id))) }, 'Clear the list') : null), problems(closed, false)),
    state.memory ? remembered(card, state.memory) : null]);
}

// What changed on the server, with the problems between, so that one can see what came before what.
let timeline = null, shownChanges = 100;
const kinds = { start: 'Server', update: 'Update', service: 'Service', container: 'Container', settings: 'Settings', action: product };

function showChanges(card) {
  const problemsHere = state.incidents.filter(i => i.isProblem).map(i => ({ at: i.openedAt, problem: i }));
  show('content', [at, timeline, problemsHere, shownChanges, new Date().toDateString()], () => {
    if (!timeline) return el('section', { class: 'card' }, el('h2', {}, 'What changed'), el('p', { class: 'quiet' }, 'The server did not answer. Its helper may be away.'));
    const oldest = timeline.length > 0 ? timeline[timeline.length - 1].at : '';
    const all = [...timeline.map(e => ({ at: e.lastAt, change: e })), ...problemsHere.filter(p => Date.parse(p.at) >= Date.parse(oldest))].sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
    const days = Map.groupBy(all.slice(0, shownChanges), e => new Date(e.at).toLocaleDateString([], { weekday: 'long', month: 'long', day: 'numeric' }));
    return [el('section', { class: 'card timeline' }, el('h2', {}, 'What changed'), el('p', { class: 'quiet' }, 'Updates, restarts, replaced containers and edited settings of the last 30 days. The AI gets the latest of them when it looks at a problem.'),
      all.length === 0 ? el('p', {}, 'No change was noticed yet.') : null,
      [...days].map(([day, list]) => [el('h3', {}, day), el('ul', { class: 'items wrap' }, list.map(e => e.problem ? problemAt(card, e.problem) : changeAt(e.change)))]),
      all.length > shownChanges ? el('button', { 'data-k': 'older', onclick: () => { shownChanges += 200; showChanges(card); } }, 'Show older ones') : null)];
  });
}

const clock = value => el('time', { class: 'quiet', datetime: value }, new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }));
const problemAt = (card, p) => el('li', {}, clock(p.openedAt), el('span', { class: 'kind bad' }, 'Problem'), el('div', {}, el('a', { href: linkTo(card.name, p.id), 'data-k': p.id }, p.title)));

function changeAt(e) {
  const more = e.times > 1 ? el('span', { class: 'quiet' }, ` ${e.times} times since ${time(e.at)}`) : null;
  const rest = e.total - e.items.length;
  return el('li', {}, clock(e.lastAt), el('span', { class: 'kind quiet' }, kinds[e.kind] ?? e.kind), el('div', {}, e.title, more,
    e.items.length > 1 ? el('details', {}, el('summary', {}, 'Show them'), el('ul', {}, e.items.map(i => el('li', {}, i)), rest > 0 ? el('li', { class: 'quiet' }, `and ${rest} more`) : null))
      : e.kind === 'action' && e.items.length === 1 ? el('span', { class: 'quiet' }, `, ${e.items[0]}`) : null));
}

// What was searched for in the memory of one server. The text stays when the page is built again.
let recall = { server: '', text: '', found: null };

async function searchMemory(server) {
  const response = recall.text.trim() === '' ? null : await call(on(server, '/memory/search'), { text: JSON.stringify({ text: recall.text.trim() }) }).catch(() => null);
  recall.found = response?.ok ? await response.json() : null;
  if (response && !response.ok) alert(await message(response));
  if (at.server === server && at.tab === 'problems' && state) showProblems(cardOf(server));
}

function searchField(server) {
  const input = el('input', { type: 'search', maxlength: 200, class: 'recall', 'data-k': 'recall', 'aria-label': 'Search the memory', placeholder: 'Search, then press Enter', value: recall.text });
  input.addEventListener('input', () => { recall.text = input.value; if (input.value === '') searchMemory(server); });
  input.addEventListener('keydown', e => { if (e.key === 'Enter') searchMemory(server); });
  return input;
}

function remembered(card, all) {
  // An older server sends no total, and cannot search.
  const canSearch = all.total !== undefined;
  if (recall.server !== card.name) recall = { server: card.name, text: '', found: null };
  const memory = recall.found ?? all;
  const may = mayChange(card), forget = (id, question) => may ? el('button', { class: 'small', 'data-k': `forget ${id}`, onclick: e => { if (confirm(question)) act(e, card.name, `/memory/${encodeURIComponent(id)}/forget`); } }, 'Forget') : null;
  const fixes = l => [...l.fixes.filter(f => f.helped > 0).map(f => el('p', { class: 'quiet' }, el('span', { class: 'good' }, 'Helped'), ` ${f.helped} of ${count(f.helped + f.failed, 'time')}: ${f.preview}`)),
    ...l.fixes.filter(f => f.helped === 0).map(f => el('p', { class: 'quiet' }, el('span', { class: 'warn' }, 'Did not help'), `: ${f.preview}`)),
    l.unaided > 0 ? el('p', { class: 'quiet' }, `Ended ${count(l.unaided, 'time')} without ${product}`) : null];
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, `What ${product} remembers`), may ? el('div', { class: 'row' }, el('button', { class: 'small', 'data-k': 'note', onclick: () => addNote(card.name) }, 'Add a note'), canSearch ? el('button', { class: 'small', 'data-k': 'memory', onclick: () => manageMemory(card) }, 'Manage') : null) : null),
    el('p', { class: 'quiet' }, all.isForAi === false ? `The AI does not use this. ${product} still remembers what helped, and offers it when no AI can be reached.`
      : 'The AI gets the few notes that fit a problem best, and what helped before. It can search for the rest. Your notes tell it what is normal here.'),
    all.isForAi === undefined ? null : el('label', { class: 'choice' }, el('input', { type: 'checkbox', checked: all.isForAi, disabled: !may, 'data-k': 'memory-ai', onclick: e => act(e, card.name, '/memory/ai', all.isForAi ? 'off' : 'on') }), 'The AI uses the memory'),
    canSearch && all.notes.length + all.lessons.length > 0 ? searchField(card.name) : null,
    recall.found ? el('p', { role: 'status' }, `Found ${count(memory.notes.length, 'note')} and ${count(memory.total, 'problem')}.`) : null,
    memory.notes.length === 0 ? null : el('ul', { class: 'items wrap' }, memory.notes.map(n => el('li', {}, el('div', {}, el('p', { class: 'note' }, n.text), el('p', { class: 'quiet' }, [n.title ? `about "${n.title}"` : null, n.by, time(n.at)].filter(Boolean).join(' · '))), forget(n.id, 'Delete this note?')))),
    memory.lessons.length === 0 ? (recall.found ? null : el('p', { class: 'quiet' }, 'When a problem ends, what helped appears here.'))
      : el('ul', { class: 'items wrap' }, memory.lessons.map(l => el('li', {}, el('div', {}, el('b', {}, l.title), el('span', { class: 'quiet' }, ` · ${count(l.times, 'time')}, last ${since(l.lastAt)}`), fixes(l)), forget(l.key, `Forget what helped against "${l.title}"?`)))));
}

let memoryOf = { name: '' };

function manageMemory(card) {
  memoryOf = card;
  $('memory-form').reset();
  $('memory-said').textContent = $('memory-error').textContent = '';
  $('memory').showModal();
}

/** @returns {Promise<any>} The answer, or null after the reason was shown. */
async function askMemory(path, body) {
  $('memory-said').textContent = $('memory-error').textContent = '';
  const response = await call(on(memoryOf.name, `/memory/${path}`), { text: body }).catch(() => null);
  if (response?.ok) return await response.json();
  $('memory-error').textContent = response ? await message(response) : 'The server could not be asked. Try again.';
  return null;
}

async function exportMemory() {
  const file = await askMemory('export', '');
  if (!file) return;
  const url = URL.createObjectURL(new Blob([JSON.stringify(file, null, 2)], { type: 'application/json' }));
  el('a', { href: url, download: `guardkeep-memory-${labelOf(memoryOf).replace(/[^A-Za-z0-9-]+/g, '-')}-${file.at.slice(0, 10)}.json` }).click();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
  $('memory-said').textContent = `Exported ${count(file.notes.length, 'note')} and ${count(file.lessons.length, 'problem')}.`;
}

async function importMemory() {
  const file = $('memory-file').files[0], replace = $('memory-replace').checked;
  if (!file) { $('memory-error').textContent = 'Choose a file first.'; return; }
  if (replace && !confirm('Everything that is remembered now is deleted first. Export it before if you may want it back. Go on?')) return;
  const done = await askMemory(replace ? 'import/replace' : 'import', await file.text());
  if (!done) return;
  $('memory-said').textContent = `Imported ${count(done.notes, 'note')} and ${count(done.lessons, 'problem')}.${done.skipped > 0 ? ` ${done.skipped} skipped, because they were here already or are never remembered.` : ''}`;
  afterMemory();
}

async function cleanMemory() {
  const days = $('memory-days').value;
  const filter = JSON.stringify({ kind: $('memory-kind').value, text: $('memory-text').value.trim(), before: days === '' ? null : new Date(Date.now() - Number(days) * 864e5).toISOString() });
  const found = await askMemory('count', filter);
  if (!found) return;
  const what = `${count(found.notes, 'note')} and what helped against ${count(found.lessons, 'problem')}`;
  if (found.notes + found.lessons === 0) { $('memory-said').textContent = 'Nothing matches.'; return; }
  if (!confirm(`Delete ${what}? This cannot be undone. An export would keep a copy.`)) return;
  if (await askMemory('clean', filter)) $('memory-said').textContent = `Deleted ${what}.`;
  afterMemory();
}

function afterMemory() {
  recall = { server: '', text: '', found: null };
  refresh();
}

let noteFor = { server: '', path: '' };

/** @param {{id: string, title: string}} [incident] The problem that the note is about. */
function addNote(server, incident) {
  noteFor = { server, path: incident ? `/incidents/${encodeURIComponent(incident.id)}/notes` : '/notes' };
  $('note-form').reset();
  $('note-about').textContent = incident ? `The AI reads it whenever this problem comes back: ${incident.title}` : 'The AI reads it before it looks at any problem of this server.';
  $('note-error').textContent = '';
  $('note').showModal();
}

function showTasks(card) {
  // A hub may show a server whose version is older.
  const may = mayChange(card), editable = may && state.alerts !== undefined;
  const path = a => `/automations/${encodeURIComponent(a.name)}`;
  show('content', [at, state.automations, may, state.timeZone], () => el('section', { class: 'card' },
    el('div', { class: 'title' }, el('h2', {}, 'Scheduled tasks'), editable ? el('button', { class: 'primary small', 'data-k': 'new', onclick: () => editTask(null, state.timeZone) }, 'New task') : null),
    state.automations.length === 0 ? el('p', { class: 'quiet' }, 'There is none yet. A task lets the AI look at something at fixed times, and reports what it found.') : el('ul', { class: 'items wrap' }, state.automations.map(a => el('li', {},
      el('div', {}, el('b', {}, a.name), el('p', { class: 'quiet' }, a.isPaused ? `${a.schedule}, paused` : `${a.schedule}, next ${time(a.next)}`),
        a.task ? el('p', { class: 'quiet' }, a.task) : null,
        a.last ? el('p', {}, el('a', { class: 'quiet', href: linkTo(card.name, a.last.id) }, `Last run ${since(a.last.openedAt)}: ${a.last.isQuiet ? 'all fine' : stateText[a.last.state].toLowerCase()}`)) : null),
      el('div', { class: 'row' },
        may ? el('button', { class: 'small', 'data-k': `run ${a.name}`, onclick: e => act(e, card.name, `${path(a)}/run`) }, 'Run now') : null,
        editable ? el('button', { class: 'small', 'data-k': `pause ${a.name}`, onclick: e => act(e, card.name, `${path(a)}/pause`, a.isPaused ? 'off' : 'on') }, a.isPaused ? 'Resume' : 'Pause') : null,
        editable && a.isOwn ? el('button', { class: 'small', onclick: () => editTask(a, state.timeZone) }, 'Change') : null,
        editable && a.isOwn ? el('button', { class: 'small', onclick: e => { if (confirm(`Delete the task "${a.name}"?`)) act(e, card.name, `${path(a)}/delete`); } }, 'Delete') : null))))));
}

// What is watched. The ticks wait here until they are saved.

let picks = { server: '', of: {} }, looks = {}, looking = '', told = {}, fresh = '';
const nameOf = key => key.slice(key.indexOf(':') + 1);

// The server whose list also shows what was removed from it.
let withRemoved = '';

function watchList(name) {
  const w = state.watched, look = looks[name], list = [];
  const states = { running: ['good', 'running'], stopped: ['bad', 'stopped'], stoppedOnPurpose: ['warn', 'stopped on purpose'], notFound: ['bad', 'not found'] };
  for (const s of w.services) {
    const at = state.now?.services.find(n => n.name === s.name)?.state;
    list.push({ key: `service:${s.name}`, isOn: true, isAdded: s.isAdded, status: states[at] ?? ['quiet', at ?? 'not checked yet'] });
  }
  for (const s of w.websites) {
    const at = state.now?.websites.find(n => n.name === s.name);
    list.push({ key: `website:${s.name}`, isOn: true, isAdded: s.isAdded, url: s.url, status: !at ? ['quiet', 'not checked yet'] : at.up ? ['good', `${at.latencyMs} ms`] : ['bad', 'down'] });
  }
  // What an application, a backup or a certificate says about itself. The lines begin with what the title above says already.
  const watch = (key, id, before) => {
    const read = (state.now?.watches ?? []).filter(r => r.id === id || r.id.startsWith(`${id}:`)), wrong = read.flatMap(r => r.findings), lines = read.flatMap(r => r.lines);
    const problem = read.find(r => r.problem)?.problem;
    return wrong.length > 0 ? ['bad', wrong.map(f => f.title).join(', ')] : problem ? ['warn', `could not be read: ${problem}`] : lines.length === 0 ? ['quiet', 'not checked yet'] : ['good', lines.map(l => l.startsWith(before) ? l.slice(before.length).replace(/^[:,]? /, '').replace(/^\*: /, '') : l).slice(0, 3).join(', ')];
  };
  // A test that is about to run says more than how the last one ended.
  const testOf = name => {
    const now = (state.now?.watches ?? []).find(r => r.id === `restore:${name}`)?.lines.find(l => /: (being tested now|the test starts soon)$/.test(l));
    return now ? ['quiet', now.slice(now.lastIndexOf(': ') + 2)] : watch(null, `restore:${name}`, `Restore of ${name}`);
  };
  for (const d of w.disks ?? []) list.push({ key: `disk:${d.name}`, isOn: d.isOn, disk: d, isAdded: d.isChosen, status: d.used == null ? [d.required ? 'bad' : 'warn', 'not there'] : ['quiet', `${percent(d.used)} used, ${size(d.free)} free`], note: d.isOn ? d.limit : 'not watched' });
  for (const k of w.kits ?? []) list.push({ key: `kit:${k.name}`, isOn: true, isFixed: !k.isAdded, isAdded: k.isAdded, note: k.title, status: watch(k, `kit:${k.name}`, k.name) });
  for (const c of w.certificates ?? []) list.push({ key: `certificate:${c.name}`, isOn: true, isAdded: c.isAdded, status: watch(c, `certificate:${c.name}`, `Certificate of ${c.name}`) });
  for (const b of w.backups ?? []) list.push({ key: `backup:${b.name}`, isOn: true, isAdded: b.isAdded, note: b.path, status: watch(b, `backup:${b.name}`, `Backup ${b.name}`), test: b.hasTest ? testOf(b.name) : null, backupName: b.name });
  for (const key of w.off) if (withRemoved === name || !w.hidden?.includes(key)) list.push({ key, isOff: true, canHide: w.hidden && !w.hidden.includes(key), status: ['quiet', 'not watched'] });
  const isNew = key => !list.some(e => e.key.toLowerCase() === key.toLowerCase());
  for (const s of look?.services ?? []) if (isNew(`service:${s}`)) list.push({ key: `service:${s}`, isFound: true, works: true, status: ['quiet', 'found, not watched'] });
  for (const s of look?.websites ?? []) if (isNew(`website:${s.name}`)) list.push({ key: `website:${s.name}`, isFound: true, works: s.works, url: s.url, service: s.service, status: [s.works ? 'quiet' : 'warn', s.text] });
  for (const k of look?.kits ?? []) if (isNew(`kit:${k.name}`)) list.push({ key: `kit:${k.name}`, isFound: true, works: true, note: k.title, status: ['quiet', 'found, not watched'] });
  for (const b of look?.backups ?? []) if (isNew(`backup:${b.backup.name}`)) list.push({ key: `backup:${b.backup.name}`, isFound: true, works: b.isRecent, backup: b.backup, note: b.backup.path, status: [b.isRecent ? 'quiet' : 'warn', b.text] });
  // Services first, then containers, and the same place whether watched or not.
  const rank = e => `${e.key.startsWith('service:docker:') ? 1 : 0} ${nameOf(e.key).toLowerCase()}`;
  return list.sort((a, b) => rank(a) < rank(b) ? -1 : 1);
}

function showWatched(card) {
  const w = state.watched, may = mayChange(card) && w?.mayChange;
  if (picks.server !== card.name) picks = { server: card.name, of: {} };
  if (!w) return show('content', [at], () => el('p', { class: 'quiet' }, 'Update this server to choose here what is watched.'));
  if (may && fresh === card.name && looking === '') lookAround(card.name);
  const list = watchList(card.name), look = looks[card.name];
  const isOn = e => picks.of[e.key] ?? !!e.isOn, changed = list.filter(e => isOn(e) !== !!e.isOn);
  const line = e => el('li', {}, el('label', { class: 'choice' }, el('input', { type: 'checkbox', checked: isOn(e), disabled: !may || e.isFixed, 'data-k': e.key, onclick: ev => { picks.of[e.key] = ev.target.checked; showWatched(card); } }),
    el('span', {}, nameOf(e.key).replace(/^docker:/, ''), el('span', { class: 'quiet' }, [e.key.startsWith('service:docker:') ? 'container' : null, e.url && e.url !== `https://${nameOf(e.key)}/` ? e.url : null, e.note, e.isFixed ? 'in the settings file' : null, e.isAdded ? e.disk ? 'changed here' : 'added here' : null].filter(Boolean).map(t => ` · ${t}`).join('')))), el('span', { class: e.status[0] }, e.status[1], e.disk && may ? [' ', el('button', { class: 'small', 'data-k': `limit ${e.key}`, onclick: () => editDisk(e.disk) }, 'Limit')] : e.canHide && may ? [' ', el('button', { class: 'small', 'data-k': `hide ${e.key}`, onclick: ev => hideWatched(ev, card.name, e.key) }, 'Remove')] : null),
    // Whether the dump can be used is worth a line of its own.
    e.test ? el('div', { class: 'restore' }, el('span', { class: e.test[0] }, `Restore test: ${e.test[1]}`), mayChange(card) ? el('button', { class: 'small', 'data-k': `test ${e.key}`, onclick: ev => act(ev, card.name, `/backups/${encodeURIComponent(e.backupName)}/test`) }, 'Test now') : null) : null);
  const part = (title, kind, none) => {
    const lines = list.filter(e => e.key.startsWith(kind));
    return el('section', { class: 'card' }, el('h2', {}, title), lines.length === 0 ? el('p', { class: 'quiet' }, none) : el('ul', { class: 'items watch' }, lines.map(line)));
  };
  show('content', [at, list, picks.of, may, looking, told[card.name], look?.notes, w.attacks, look?.webLogs, attackPick, w.mayChange, w.new, w.jobs, w.hidden, withRemoved, Math.floor(Date.now() / 60000)], () => [
    el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'What is watched here'), may ? el('div', { class: 'row' },
      el('button', { class: 'small', 'data-k': 'look', disabled: looking !== '', onclick: () => lookAround(card.name) }, looking === card.name ? 'Looking…' : 'Look for more'),
      el('button', { class: 'small', 'data-k': 'add-watch', onclick: addWatch }, 'Add by name')) : null),
      el('p', { class: 'quiet' }, !w.mayChange ? 'The settings file of this server says that this can only be changed there.'
        : isPhone ? 'You can change this on a computer.'
        : !may ? 'Only a hub that may manage this server can change this here.'
        : `Tick what ${product} should watch, then save. Everything is tried first. If something you added here stops, ${product} may offer to restart it, but always asks you.`),
      look && looking === '' && !told[card.name] ? el('p', { role: 'status' }, list.some(e => e.isFound) ? `Found ${count(list.filter(e => e.isFound).length, 'thing')} that ${list.filter(e => e.isFound).length === 1 ? 'is' : 'are'} not watched yet.` : 'Everything that was found is in the list already.') : null,
      (look?.notes ?? []).map(n => el('p', { class: 'warn' }, n)),
      told[card.name] ? el('p', { class: told[card.name].isWrong ? 'bad' : 'good', role: 'status' }, told[card.name].text) : null,
      w.hidden?.length > 0 ? el('p', { class: 'quiet' }, `${count(w.hidden.length, 'entry', 'entries')} removed from the lists. `, el('button', { class: 'small', 'data-k': 'removed', onclick: () => { withRemoved = withRemoved === card.name ? '' : card.name; showWatched(card); } }, withRemoved === card.name ? 'Hide' : 'Show')) : null,
      changed.length === 0 ? null : el('div', { class: 'row after' }, el('button', { class: 'primary', 'data-k': 'save', onclick: e => savePicks(e, card.name) }, `Save ${count(changed.length, 'change')}`), el('button', { 'data-k': 'discard', onclick: () => { picks.of = {}; showWatched(card); } }, 'Discard'))),
    newThings(card),
    el('div', { class: 'pair' }, part('Services and containers', 'service:', 'None yet.'), part('Websites', 'website:', 'None yet.')),
    w.disks ? el('div', { class: 'pair' }, part('Disks', 'disk:', 'None seen yet.'), part('Databases and other applications', 'kit:', 'None yet. "Look for more" finds what a kit knows, such as PostgreSQL, MySQL and Redis.')) : null,
    attackCard(card, may),
    jobList(card, may),
    w.disks ? el('div', { class: 'pair' }, part('Backup folders', 'backup:', 'None yet. Add the folder in which your backups end up, and you hear when no new file comes.'), w.certificates ? part('Certificates', 'certificate:', 'None yet. Those of websites with https appear by themselves.') : null) : null,
    el('p', { class: 'quiet' }, w.disks ? 'Log files, and what may be done without asking, are in the settings file on the server.' : 'Update this server to choose here also disks, databases, certificates and backups.')]);
}

const times = minutes => minutes % 1440 === 0 ? count(minutes / 1440, 'day') : minutes % 60 === 0 ? count(minutes / 60, 'hour') : count(minutes, 'minute');

let attackPick = null;
const logName = name => name.replace(/^docker:/, '');

// Whether anybody looks for attacks here. Off by itself where another program does that already.
function attackCard(card, may) {
  const a = state.watched.attacks, look = looks[card.name], pick = attackPick?.server === card.name ? attackPick : null, isLooking = looking === card.name;
  if (!a) return null;
  const open = () => { attackPick = { server: card.name, logs: null }; lookAround(card.name); };
  const close = () => { attackPick = null; showWatched(card); };
  const save = async (e, attacks) => {
    e.currentTarget.disabled = true;
    const wrong = await changeWatched(card.name, { attacks });
    if (wrong) told[card.name] = { isWrong: true, text: `Nothing was changed. ${wrong}` };
    attackPick = null;
    delete looks[card.name];
    await refresh();
  };
  const found = look?.webLogs ?? [], offered = [...found, ...a.logs.filter(l => !found.some(f => f.name === l)).map(name => ({ name, requests: 0 }))];
  const chosen = pick?.logs ?? (a.isOn && a.logs.length > 0 ? a.logs : found.map(f => f.name));
  const choose = (name, on) => { attackPick = { server: card.name, logs: on ? [...chosen, name] : chosen.filter(l => l !== name) }; showWatched(card); };
  const mine = state.watched.logs;
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Logs and attacks'), may && !pick ? el('div', { class: 'row' }, el('button', { class: a.isOn ? 'small' : 'small primary', 'data-k': 'attacks', disabled: looking !== '', onclick: open }, a.isOn ? 'Choose logs' : 'Switch on and choose logs'),
    a.isOn ? el('button', { class: 'small', 'data-k': 'attacks-off', onclick: e => { if (confirm(`Stop looking for attacks on ${labelOf(card)}? You no longer hear of password guessing, scanners and floods.`)) save(e, { on: false, logs: a.logs }); } }, 'Switch off') : null) : null),
    a.isOn && pick ? el('p', { class: 'quiet' }, 'The logins to the server are always searched for password guessing.') : a.isOn ? [el('p', { class: 'quiet' }, `Every minute, ${product} searches these for attacks:`),
      el('ul', { class: 'items' }, [el('li', {}, el('span', {}, 'Logins to the server', el('span', { class: 'quiet' }, ' · for password guessing')), el('span', { class: 'quiet' }, 'always')),
        a.logs.map(l => el('li', {}, el('span', {}, logName(l), el('span', { class: 'quiet' }, `${l.startsWith('docker:') ? ' · output of the container' : ' · log file'}, for scanners and floods`)), el('span', { class: 'quiet' }, 'chosen')))]),
      a.logs.length > 0 ? null : el('p', { class: 'warn' }, 'No log of a web server is chosen, so scanners and floods are not noticed.')]
      : el('p', { class: 'warn' }, `${product} does not look for attacks on this server, so you do not hear of password guessing, scanners and floods from it.`),
    a.problem ? el('p', { class: 'bad' }, `The last search did not work: ${a.problem}`) : null,
    !pick ? null : isLooking || !look ? el('p', { class: 'quiet', role: 'status' }, isLooking ? 'Looking for logs of web servers…' : 'The logs could not be read.') : [
      look.attackGuard ? el('p', {}, `${look.attackGuard} watches for attacks here too. With both, you hear of most attacks twice.`) : null,
      offered.length === 0 ? el('p', {}, 'No log with visitors from the internet was found, so there is none to choose.') : [el('p', {}, 'Tick the logs to search, then save:'),
        offered.map(l => el('label', { class: 'choice' }, el('input', { type: 'checkbox', checked: chosen.includes(l.name), 'data-k': `log ${l.name}`, onclick: e => choose(l.name, e.target.checked) }), el('span', {}, logName(l.name), el('span', { class: 'quiet' }, ` · ${l.requests > 0 ? `${count(l.requests, 'recent request')} from the internet` : 'no recent request from the internet'}`))))],
      el('p', { class: 'quiet' }, 'Offered are the containers and the log files in the settings that show visitors from the internet with their own addresses. Is a log file missing? On the server, run ', el('code', {}, 'sudo guardkeep edit'), ' and add its name and path to ', el('code', {}, 'diagnostics.logs'), '.')],
    pick && !isLooking ? el('div', { class: 'row after' }, look ? el('button', { class: 'primary', 'data-k': 'attacks-save', onclick: e => save(e, { on: true, logs: chosen }) }, a.isOn ? 'Save' : 'Watch for attacks') : null, el('button', { 'data-k': 'attacks-close', onclick: close }, 'Cancel')) : null,
    !mine ? null : el('p', { class: 'quiet' }, mine.length === 0 ? 'No log file is in the settings for the AI to read when it looks into a problem.' : `When the AI looks into a problem, it may also read ${mine.length === 1 ? 'the log' : 'the logs'} ${mine.map(logName).join(', ')}, as the settings say.`));
}

function jobList(card, may) {
  const jobs = state.watched.jobs;
  if (!jobs) return null;
  const status = j => j.isLate ? ['bad', j.lastAt ? `late, last report ${since(j.lastAt)}` : 'did not report'] : j.hasFailed ? ['bad', `ended with ${j.lastCode} ${since(j.lastAt)}`] : j.lastAt ? ['good', `reported ${since(j.lastAt)}`] : ['quiet', 'no report yet'];
  return el('section', { class: 'card' }, el('div', { class: 'title' }, el('h2', {}, 'Jobs that report in'), may ? el('button', { class: 'small', 'data-k': 'add-job', onclick: () => editJob(null) }, 'Expect a job') : null),
    el('p', { class: 'quiet' }, `${product} starts none of these. They are jobs that already run on this server by themselves, such as a nightly import in the crontab. Each calls ${product} when it is done, and you hear when one failed or did not call in time.`),
    jobs.length === 0 ? el('p', { class: 'quiet' }, 'None yet. "Expect a job" gives you one line to add to the job.')
      : el('ul', { class: 'items watch' }, jobs.map(j => el('li', {}, el('span', {}, j.name, el('span', { class: 'quiet' }, ` · every ${times(j.everyMinutes).replace(/^1 /, '')}, at most ${times(j.lateMinutes)} late`)),
        el('span', { class: status(j)[0] }, status(j)[1], may ? [' ', el('button', { class: 'small', 'data-k': `job ${j.id}`, onclick: () => editJob(j) }, 'Change'), ' ',
          el('button', { class: 'small', 'data-k': `job-off ${j.id}`, onclick: e => { if (confirm(`Stop waiting for the job "${j.name}"? Take the call out of the job too.`)) act(e, card.name, `/jobs/${j.id}/remove`); } }, 'Remove')] : null)))));
}

let job = null;

async function editJob(j) {
  job = j;
  $('job-form').reset();
  $('job-title').textContent = j ? 'Change the job' : 'Expect a job';
  $('job-name').value = j?.name ?? '';
  for (const [id, minutes] of [['every', j?.everyMinutes ?? 1440], ['late', j?.lateMinutes ?? 60]]) {
    const unit = minutes % 1440 === 0 ? 1440 : minutes % 60 === 0 ? 60 : 1;
    $(`job-${id}`).value = minutes / unit;
    $(`job-${id}-unit`).value = unit;
  }
  $('job-error').textContent = '';
  $('job-how').hidden = true;
  $('job').showModal();
  const response = j ? await call(on(at.server, `/jobs/${j.id}/show`), {}).catch(() => null) : null;
  if (response?.ok && job === j) showHow(await response.json());
}

function showHow(how) {
  $('job-command').replaceChildren(command(how.command));
  $('job-example').textContent = how.example;
  $('job-how').hidden = false;
}

/** Something appeared on the server. A person says once whether it should be watched. */
function newThings(card) {
  const things = state.watched?.new ?? [], may = mayChange(card);
  const yes = async (event, thing) => {
    const [kind, name] = [thing.key.slice(0, thing.key.indexOf(':')), nameOf(thing.key)], button = event.currentTarget;
    button.disabled = true;
    button.textContent = 'Trying it…';
    let change = kind === 'service' ? { services: [name] } : kind === 'kit' ? { kits: [name] } : kind === 'website' ? { websites: [{ name, url: `https://${name}/` }] } : null;
    if (!change) {
      // The folder and what is in it, as the server sees them now.
      const response = await call(on(card.name, '/look'), {}).catch(() => null), found = response?.ok ? (await response.json()).backups?.find(b => b.backup.name === name) : null;
      if (found) change = { backups: [found.backup] };
    }
    const wrong = change ? await changeWatched(card.name, change) : 'It is no longer there.';
    button.disabled = false;
    button.textContent = 'Watch it';
    if (wrong) alert(`It is not watched. ${wrong}`);
    refresh();
  };
  return things.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'New on this server'), el('ul', { class: 'items' }, things.map(t => el('li', {}, el('span', {}, t.title),
    may ? el('div', { class: 'row' }, el('button', { class: 'small primary', 'data-k': `new ${t.key}`, onclick: e => yes(e, t) }, 'Watch it'), el('button', { class: 'small', 'data-k': `leave ${t.key}`, onclick: e => act(e, card.name, `/new/${encodeURIComponent(t.key)}/leave`, '') }, 'Not this one')) : null))));
}

let disk = null;

function editDisk(d) {
  disk = d;
  $('disk-form').reset();
  $('disk-title').textContent = `Limit of the disk ${d.name}`;
  // Without a number of its own, a disk has the usual limit, unless it has one in GB.
  $('disk-percent').value = d.percent ?? (d.freeGb == null ? d.usual : '');
  $('disk-free').value = d.freeGb ?? '';
  $('disk-required').checked = d.required;
  $('disk-reset').hidden = !d.isChosen;
  $('disk-error').textContent = '';
  $('disk').showModal();
}

async function saveDisk(change) {
  const wrong = await changeWatched(at.server, change);
  $('disk-error').textContent = wrong;
  if (wrong) return;
  $('disk').close();
  refresh();
}

async function lookAround(server) {
  looking = server;
  delete told[server];
  if (at.server === server && at.tab === 'watched' && state?.watched) showWatched(cardOf(server));
  const response = await call(on(server, '/look'), {}).catch(() => null);
  if (response?.ok) {
    looks[server] = await response.json();
    // Right after a server was added, what works is ticked, and the person takes away what is not wanted.
    if (fresh === server && picks.server === server && at.server === server) for (const e of watchList(server)) if (e.isFound && e.works) picks.of[e.key] ??= true;
  } else told[server] = { isWrong: true, text: response ? await message(response) : 'The server could not be asked. Try again.' };
  if (fresh === server) fresh = '';
  looking = '';
  refresh();
}

/** @returns {Promise<string>} Why it did not work, or nothing. */
async function changeWatched(server, change) {
  const send = anyway => call(on(server, '/watched'), { text: JSON.stringify({ ...change, anyway }) });
  try {
    let response = await send(false);
    if (response.status === 409) {
      const doubts = await message(response);
      if (!confirm(`${doubts}\n\nSave it anyway?`)) return doubts;
      response = await send(true);
    }
    if (!response.ok) return await message(response);
    told[server] = { text: ['Saved.', ...(await response.json()).lines].join(' ') };
    return '';
  } catch {
    return 'The server could not be asked. Try again.';
  }
}

async function hideWatched(event, server, key) {
  event.currentTarget.disabled = true;
  const wrong = await changeWatched(server, { hide: [key] });
  told[server] = wrong ? { isWrong: true, text: `Nothing was changed. ${wrong}` } : { text: `${nameOf(key).replace(/^docker:/, '')} was removed from the list.` };
  delete picks.of[key];
  await refresh();
}

async function savePicks(event, server) {
  event.currentTarget.disabled = true;
  const all = watchList(server).filter(e => (picks.of[e.key] ?? !!e.isOn) !== !!e.isOn);
  const disks = all.filter(e => e.disk).map(e => ({ path: e.disk.name, enabled: !e.isOn, percent: e.disk.percent, freeGb: e.disk.freeGb, required: e.disk.required }));
  const chosen = all.filter(e => !e.disk), added = chosen.filter(e => e.isFound);
  const services = added.filter(e => e.key.startsWith('service:')).map(e => nameOf(e.key)), restore = chosen.filter(e => e.isOff).map(e => e.key), remove = chosen.filter(e => e.isOn).map(e => e.key);
  const watched = service => services.includes(service) || restore.includes(`service:${service}`) || state.watched.services.some(s => s.name === service) && !remove.includes(`service:${service}`);
  const wrong = await changeWatched(server, { services, restore, remove, disks, kits: added.filter(e => e.key.startsWith('kit:')).map(e => nameOf(e.key)), backups: added.filter(e => e.backup).map(e => e.backup), websites: added.filter(e => e.url).map(e => ({ name: nameOf(e.key), url: e.url, service: watched(e.service) ? e.service : '' })) });
  if (wrong) told[server] = { isWrong: true, text: `Nothing was changed. ${wrong}` };
  else if (picks.server === server) picks.of = {};
  await refresh();
  // The same data would leave the button as it is.
  delete $('content').dataset.key;
  if (at.server === server && at.tab === 'watched' && state?.watched) showWatched(cardOf(server));
}

function addWatch() {
  $('watch-form').reset();
  $('watch-service').replaceChildren(el('option', { value: '' }, 'I do not know'), ...state.watched.services.map(s => el('option', { value: s.name }, s.name.replace(/^docker:/, ''))));
  // Only a database in a container shows which image the test needs. An older server cannot test at all.
  const testable = (state.watched.kits ?? []).filter(k => k.canRestore);
  $('watch-test').replaceChildren(el('option', { value: '' }, 'No, only look at names, sizes and dates'), ...testable.map(k => el('option', { value: k.name }, `Every week, with a copy of ${k.name} (${k.title})`)));
  $('watch-test-part').hidden = testable.length === 0;
  $('watch-error').textContent = '';
  // An older server does not know these.
  for (const kind of ['backup', 'certificate']) $(`watch-kind-${kind}`).hidden = $(`watch-kind-${kind}`).disabled = !(kind === 'backup' ? state.watched.backups : state.watched.certificates);
  showWatchParts();
  $('watch').showModal();
}

function showWatchParts() {
  const kind = $('watch-kind').value, isSite = kind === 'website', isBackup = kind === 'backup';
  $('watch-site').hidden = !isSite;
  $('watch-url').required = isSite;
  $('watch-backup').hidden = !isBackup;
  $('watch-path').required = $('watch-hours').required = isBackup;
  $('watch-name').required = !isSite;
  $('watch-name-label').textContent = { website: 'Name on this page (optional)', container: 'Name of the container', service: 'Name of the service', backup: 'Name on this page', certificate: 'Host name, with a port if it is not 443, such as mail.example.com:993' }[kind];
  $('watch-name').maxLength = isSite || isBackup ? 60 : 256;
}

function showMessages(card) {
  const alerts = state.alerts, may = mayChange(card);
  const summary = card.name === 'local' && !fleet.isHub && !isPhone;
  show('content', [at, alerts, may, summary ? week : null], () => !alerts ? el('p', { class: 'quiet' }, 'Update this server to switch its messages on and off here.') : [
    el('section', { class: 'card' }, el('h2', {}, 'Send messages about'),
      el('p', { class: 'quiet' }, alerts.alertsItself ? 'What is switched off still appears here, but sends no message.' : 'This server has no Telegram, e-mail or webhook of its own. The switches count for messages of its hub.'),
      alerts.topics.map(t => el('label', { class: 'choice' }, el('input', { type: 'checkbox', checked: t.isOn, disabled: !may, 'data-k': t.id, onclick: e => act(e, card.name, `/alerts/${t.id}`, t.isOn ? 'off' : 'on') }), t.title)),
      el('p', { class: 'quiet' }, 'Attacks come as one summary in the morning, and you always hear at once when somebody signs in after an attack.')),
    summary ? weekCard() : null,
    summary ? statusCard() : null,
    alerts.problems.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'Single problems without messages'), el('ul', { class: 'items' }, alerts.problems.map(p => el('li', {}, el('span', {}, p.title),
      may ? el('button', { class: 'small', onclick: e => act(e, card.name, `/alerts/${encodeURIComponent(p.id)}`, 'on') }, 'Switch on') : null))))]);
}

// Off until somebody switches it on, because it is the one thing that happens without a person.
function autoBlock(card, may) {
  const on = state.blocksByItself, possible = !state.blockingProblem && !state.dryRun;
  const question = `Block clear attackers on ${labelOf(card)} for 24 hours without asking you? That is who fails 20 logins in a day, or tries at least 5 known weak spots of websites and gets none. You can unblock each here.`;
  return el('div', { class: 'after' }, el('label', { class: 'choice' }, el('input', { type: 'checkbox', checked: on, disabled: !may || (!on && !possible), 'data-k': 'auto-block',
    onclick: e => { if (on || confirm(question)) act(e, card.name, '/auto-block', on ? 'off' : 'on'); else e.preventDefault(); } }), 'Block clear attackers for 24 hours without asking'),
    el('p', { class: 'quiet' }, 'Never an address that signed in lately, one of Cloudflare, or one in harness.firewall.neverBlock. Put your own address there if it does not change. Ranges and everything less clear still wait for you.'));
}

function showSafety(card) {
  const may = mayChange(card), changes = state.changes ?? [];
  show('content', [at, state.blocks, state.blockingProblem, state.blocksByItself, state.dryRun, changes, state.actions, may, state.watched?.attacks], () => [
    state.watched?.attacks?.isOn === false ? el('p', { class: 'notice' }, `${product} does not look for attacks on this server. `, el('a', { href: link(card.name, 'watched') }, 'Switch it on under "Watched"')) : null,
    el('section', { class: 'card' }, el('h2', {}, 'Blocked addresses'), state.blockingProblem && !state.isBlockingBroken ? el('p', { class: 'warn' }, state.blockingProblem) : null, state.blocks.length === 0 ? el('p', { class: 'quiet' }, `${product} blocks no address at the moment.`) : el('ul', { class: 'items' }, state.blocks.map(b => el('li', {},
      el('span', {}, b.address, el('span', { class: 'quiet' }, ` until ${time(b.until)}`)), may ? el('button', { class: 'small', onclick: e => act(e, card.name, `/blocks/${encodeURIComponent(b.address)}/remove`) }, 'Unblock') : null))),
      state.blocksByItself === null || state.blocksByItself === undefined ? null : autoBlock(card, may)),
    changes.length === 0 ? null : el('section', { class: 'card' }, el('h2', {}, 'What you can take back'), el('ul', { class: 'items' }, changes.map(c => el('li', {},
      el('span', {}, c.title, el('span', { class: 'quiet' }, ` since ${time(c.at)}`)), may ? el('button', { class: 'small', onclick: e => act(e, card.name, `/changes/${encodeURIComponent(c.id)}/undo`) }, 'Undo') : null)))),
    el('section', { class: 'card' }, el('h2', {}, `What ${product} may do here`), el('p', { class: 'quiet' }, 'The AI can only propose these actions. The settings file decides which of them run without asking.'),
      el('ul', { class: 'items' }, state.actions.map(a => el('li', {}, el('span', {}, el('code', {}, a.name), el('br'), el('span', { class: 'quiet' }, a.description)), el('span', { class: a.mode === 'auto' ? 'warn' : 'quiet' }, a.mode === 'auto' ? 'runs by itself' : 'asks first'))))),
    card.name === 'local' || isPhone ? null : el('section', { class: 'card' }, el('h2', {}, 'Connection to the hub'), el('p', { class: 'quiet' }, 'After you remove it, this hub no longer watches the server.'), removal(card))]);
}

// One investigation.

let opened = '';

async function showPanel(mine) {
  const { of, incident: id } = at;
  if (!id || !(of === 'fleet' ? fleet.isHub : cardOf(of))) return closePanel();
  const response = await call(on(of, `/incidents/${encodeURIComponent(id)}`));
  if (mine !== turn) return;
  if (response.status === 404) { location.hash = link(at.server, at.tab); return; }
  if (!response.ok) return;
  const incident = await response.json();
  if (mine !== turn) return;
  const isNew = opened !== `${of}/${id}`, may = isManaged(of);
  if (isNew) $('reply').value = '';
  opened = `${of}/${id}`;
  $('panel').hidden = false;
  const known = (at.server === of ? state?.incidents : cardOf(of)?.problems)?.find(i => i.id === id);
  const busy = incident.state === 'queued' || incident.state === 'investigating';
  $('reply-form').hidden = !may;
  $('reply').placeholder = busy ? 'The AI is working…' : 'Ask or give a hint';
  $('reply-form').querySelector('button').disabled = busy;

  const canNote = may && !isPhone && incident.ruleKey && at.server === of && !!state?.memory;
  show('panel-head', [of, incident.title, incident.state, known?.isSilent, known?.canBeSilent, known?.canIgnore, may, canNote], () => [
    el('div', { class: 'title' }, el('h2', {}, incident.title), el('button', { class: 'plain', 'data-k': 'close', 'aria-label': 'Close', onclick: () => { location.hash = link(at.server, at.tab); } }, '✕')),
    el('div', { class: 'row' }, el('span', {}, el('span', { class: stateClass[incident.state] ?? 'quiet' }, stateText[incident.state]), el('span', { class: 'quiet' }, ` · ${of === 'fleet' ? 'all servers' : labelOf(cardOf(of))}`)),
      may && !isPhone && known?.canBeSilent ? el('button', { class: 'small', 'data-k': 'silent', onclick: e => act(e, of, `/alerts/${id}`, known.isSilent ? 'on' : 'off') }, known.isSilent ? 'Send messages again' : 'No messages about this') : null,
      may && !isPhone && known && canIgnore({ ...known, state: incident.state }) ? el('button', { class: 'small', 'data-k': 'ignore', onclick: e => ignore(e, of, [known]) }, 'Ignore') : null,
      canNote ? el('button', { class: 'small', 'data-k': 'note', onclick: () => addNote(of, incident) }, 'Add a note') : null)]);

  const body = $('panel-body'), wasAtEnd = body.scrollHeight - body.scrollTop - body.clientHeight < 60;
  const notBlocking = known?.isAttack && incident.state !== 'resolved' && at.server === of ? state?.blockingProblem : null;
  // The AI may see it differently, or not have looked at all. Whom to block is for a person to say.
  const isFree = may && !isPhone && at.server === of && !busy && !state?.blockingProblem, attacker = isFree ? known?.attacker : null, range = isFree ? known?.attackerRange : null;
  const block = (attacker || range) && (state.blocks.find(b => b.address === range) ?? state.blocks.find(b => b.address === attacker));
  const isProposed = action => incident.proposals.some(p => p.action === action && ['pending', 'running'].includes(p.state));
  const canBlock = attacker && !block && !isProposed('block_address'), canBlockRange = range && block?.address !== range && state.actions.some(a => a.name === 'block_range') && !isProposed('block_range');
  const others = canBlockRange ? new Set(state.incidents.filter(i => i.attackerRange === range && i.attacker && i.attacker !== attacker).map(i => i.attacker)).size : 0;
  const changed = show('panel-body', [of, id, incident, may, notBlocking, attacker, range, block, canBlock, canBlockRange, others], () => [
    notBlocking ? el('p', { class: 'notice' }, notBlocking) : block ? el('p', { class: 'told good' }, `${block.address} is blocked until ${time(block.until)}. "Safety" ends that.`) : null,
    ...conversation(incident, of, may),
    others > 0 ? el('p', {}, `${count(others, 'other address', 'other addresses')} of the range ${range} attacked here lately.`) : null,
    canBlock || canBlockRange ? el('div', { class: 'row' }, canBlock ? el('button', { 'data-k': 'block', onclick: e => { if (confirm(`Block all traffic from ${attacker} for 24 hours?`)) act(e, of, `/incidents/${encodeURIComponent(id)}/block`); } }, `Block ${attacker}`) : null,
      canBlockRange ? el('button', { 'data-k': 'block-range', onclick: e => { if (confirm(`Block all traffic from the whole range ${range} for 24 hours? Others who use an address of it cannot reach this server either, and neither can you if yours is one of them.`)) act(e, of, `/incidents/${encodeURIComponent(id)}/block-range`); } }, `Block the range ${range}`) : null) : null]);
  if (!changed) return;
  // What was opened to read is the answer; what is going on is at the end.
  const answer = body.querySelector('.latest');
  if (isNew && answer) body.scrollTop += answer.getBoundingClientRect().top - body.getBoundingClientRect().top - 16;
  else if (isNew || wasAtEnd) body.scrollTop = body.scrollHeight;
}

function closePanel() {
  opened = '';
  $('panel').hidden = true;
  delete $('panel-body').dataset.key;
}

function conversation(incident, of, may) {
  const last = incident.entries.findLastIndex(e => e.kind === 'diagnosis'), base = `/incidents/${encodeURIComponent(incident.id)}`;
  const cards = pending => incident.proposals.filter(p => p.state !== 'expired' && (p.state === 'pending') === pending).map(p => el('div', { class: `proposal ${p.state === 'pending' ? '' : 'done'}` },
    el('p', { class: 'preview' }, p.preview), p.estimate ? el('p', { class: 'quiet' }, p.estimate) : null, prose(p.reason),
    p.state !== 'pending' ? el('p', { class: p.state === 'succeeded' ? 'good' : p.state === 'failed' ? 'bad' : 'quiet' }, proposalText[p.state] + (p.result ? `: ${p.result}` : ''), p.helped === true ? ' The problem was gone after it.' : p.helped === false ? el('span', { class: 'warn' }, ' The problem was still there after it.') : null)
      : !may ? el('p', { class: 'quiet' }, 'Waits for approval on the server itself.')
      : isPhone && p.action === 'run_command' ? el('p', { class: 'quiet' }, 'The AI wrote this command, so it can only be approved on a computer.')
      : el('div', { class: 'row' }, el('button', { class: 'primary', onclick: e => act(e, of, `${base}/proposals/${encodeURIComponent(p.id)}/approve`) }, 'Approve and run'), el('button', { onclick: e => act(e, of, `${base}/proposals/${encodeURIComponent(p.id)}/decline`) }, 'Decline'))));
  const busy = incident.state === 'queued' || incident.state === 'investigating';
  return [
    ...incident.entries.flatMap((e, i) => i === last && incident.diagnosis ? [el('div', { class: 'latest' }, diagnosis(incident.diagnosis, cards(true))), ...cards(false)] : [entry(e)]),
    ...(last >= 0 && incident.diagnosis ? [] : [incident.diagnosis ? el('div', { class: 'latest' }, diagnosis(incident.diagnosis, [])) : null, ...cards(true), ...cards(false)]),
    busy ? el('p', { class: 'quiet', role: 'status' }, stateText[incident.state]) : null,
    tokens(incident.tokens)];
}

const about = n => (n < 1000 ? n : Number(n.toPrecision(3))).toLocaleString('en');

// What the AI used, for one server or for all of them.
function tokensCard(servers) {
  const rows = servers.filter(s => s.tokens), spans = [['lastHour', 'Last hour'], ['today', 'Today'], ['week', '7 days'], ['month', '30 days'], ['total', 'Total']];
  if (rows.length === 0) return null;
  const sum = key => rows.reduce((t, s) => ({ input: t.input + s.tokens[key].input, output: t.output + s.tokens[key].output }), { input: 0, output: 0 });
  const used = t => el('td', { title: `${about(t.input)} read, ${about(t.output)} written` }, about(t.input + t.output));
  const line = (name, of, kind) => el('tr', { class: kind }, el('th', { scope: 'row' }, name), spans.map(([key]) => used(of(key))));
  const total = sum('total'), first = rows.map(s => s.tokens.since).sort()[0], older = servers.length - rows.length;
  return el('section', { class: 'card' }, el('h2', {}, 'Tokens used by the AI'),
    el('div', { class: 'table' }, el('table', {}, el('thead', {}, el('tr', {}, el('td', {}), spans.map(([, name]) => el('th', { scope: 'col' }, name)))),
      el('tbody', {}, rows.length > 1 ? [rows.map(s => line(labelOf(s), key => s.tokens[key])), line('All servers', sum, 'sum')] : line(labelOf(rows[0]), key => rows[0].tokens[key])))),
    el('p', { class: 'quiet' }, `Read and written together. Of the total, ${about(total.input)} were read and ${about(total.output)} written since ${new Date(first).toLocaleDateString('en', { day: 'numeric', month: 'long', year: 'numeric' })}.${rows.some(s => s.tokens.total.isEstimated) ? ' Some are estimates, because a model did not say.' : ''}${servers.length > 1 ? ' What a server asks the AI of the hub counts for that server.' : ''}${older > 0 ? ` ${count(older, 'server')} without numbers: not connected, or not updated yet.` : ''}`));
}

function tokens(t) {
  if (!t) return null;
  return el('p', { class: 'quiet' }, `The AI used ${t.isEstimated ? 'about ' : ''}${about(t.input + t.output)} tokens here: ${about(t.input)} read and ${about(t.output)} written, in ${count(t.answers, 'step')}.${t.isEstimated ? ' This is an estimate, because the model does not say.' : ''}`);
}

function entry(e) {
  const when = el('time', { class: 'quiet', datetime: e.at }, time(e.at));
  const names = { problem: 'Problem', task: 'Scheduled task', check: 'Checked', rejected: 'The AI was corrected', diagnosis: 'Earlier answer', action: 'Action', note: 'Note' };
  if (e.kind === 'person') return el('div', { class: 'said' }, e.text, when);
  if (e.kind === 'check' && e.title === 'recent_changes()') return el('details', { class: 'step' }, el('summary', {}, when, 'What changed before'), el('pre', {}, e.text));
  if (e.kind === 'check' || e.kind === 'action') return el('details', { class: 'step' }, el('summary', {}, when, `${names[e.kind]}: ${e.title}`), el('pre', {}, e.text));
  if (e.kind === 'diagnosis') return el('details', { class: 'step' }, el('summary', {}, when, names[e.kind]), prose(e.text));
  if (e.kind === 'rejected') return el('details', { class: 'step' }, el('summary', {}, when, names[e.kind]), el('pre', {}, e.text));
  return el('div', { class: 'told' }, when, el('b', {}, e.title || (names[e.kind] ?? e.kind)), el('p', { class: 'note' }, e.text));
}

// Servers of the hub.

function addServer() {
  $('add-command').replaceChildren(command(`sudo guardkeep join-hub ${fleet.id}`));
  $('add-calls').hidden = !fleet.port;
  $('add-command-calls').replaceChildren(command(`sudo guardkeep join-hub HUB:${fleet.port}/${fleet.id}`));
  $('add-message').textContent = '';
  document.body.classList.remove('menu-open');
  $('add').showModal();
}

const removal = card => el('div', { class: 'row after' }, el('button', { onclick: () => removeServer(card.name), 'data-k': 'remove' }, 'Remove from the hub'));

async function removeServer(name) {
  if (!confirm(`Remove ${name} from the hub? The hub refuses its key from now on. Run "sudo guardkeep leave-hub" on the server too, so that it no longer trusts this hub.`)) return;
  await call(`/hub/servers/${encodeURIComponent(name)}/remove`, {});
  location.hash = link('fleet');
  refresh();
}

// Security updates on several servers.

let plan = '';

async function lookForUpdates() {
  plan = '';
  $('updates-list').replaceChildren();
  $('updates-error').textContent = '';
  $('updates-looking').hidden = false;
  $('updates-how').hidden = $('updates-start').hidden = true;
  $('updates').showModal();
  const response = await call('/hub/updates/look', {}).catch(() => null);
  $('updates-looking').hidden = true;
  if (!response?.ok) { $('updates-error').textContent = 'The servers could not be asked. Try again.'; return; }
  const answer = await response.json(), name = s => cardOf(s.name) ? labelOf(cardOf(s.name)) : s.name;
  plan = answer.plan;
  $('updates-list').replaceChildren(...answer.servers.map(s => s.problem ? el('p', { class: 'none' }, el('b', {}, name(s)), el('span', { class: 'quiet' }, ` ${s.problem}`))
    : el('div', {}, el('label', { class: 'choice' }, el('input', { type: 'checkbox', value: s.name, checked: true }), el('b', {}, name(s))), el('pre', {}, s.preview))));
  $('updates-how').hidden = $('updates-start').hidden = answer.servers.every(s => s.problem);
}

async function stopUpdates() {
  await call('/hub/updates/stop', {});
  refresh();
}

// Scheduled tasks.

const days = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
let edited = '';

function editTask(task, zone) {
  edited = task?.name ?? '';
  $('task-title').textContent = task ? 'Change the task' : 'New scheduled task';
  $('task-name').value = edited;
  $('task-kind').value = task?.kind ?? '';
  $('task-text').value = task?.task ?? '';
  $('task-time').value = task?.at || '07:00';
  $('task-zone').textContent = `in the time zone of the server, ${zone}`;
  $('task-days').replaceChildren(...days.map(d => el('label', { class: 'choice' }, el('input', { type: 'checkbox', value: d, checked: task?.days.some(t => t.toLowerCase() === d.toLowerCase()) }), d.slice(0, 3))));
  const minutes = task?.everyMinutes || 360, unit = minutes % 60 === 0 ? 60 : 1;
  $('task-number').value = minutes / unit;
  $('task-unit').value = unit;
  $('task-form').elements['task-when'].value = task?.everyMinutes ? 'every' : 'at';
  $('task-report').checked = task?.reports ?? true;
  $('task-error').textContent = '';
  showTaskParts();
  $('task').showModal();
}

function showTaskParts() {
  const own = $('task-kind').value === '', daily = $('task-form').elements['task-when'].value === 'at';
  $('task-own').hidden = !own;
  $('task-routine').hidden = own;
  $('task-text').required = own;
  $('task-at').hidden = !daily;
  $('task-time').required = daily;
  $('task-every').hidden = daily;
  $('task-number').required = !daily;
}

// What the person does.

$('login-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('login-error').textContent = '';
  const response = await call('/login', { token: $('token').value });
  if (!response.ok) { $('login-error').textContent = 'That is not the token.'; return; }
  $('token').value = '';
  refresh();
});
$('ask-form').addEventListener('submit', async e => {
  e.preventDefault();
  const server = at.server, response = await call(on(server, '/incidents'), { text: $('ask').value });
  if (!response.ok) return alert(await message(response));
  $('ask').value = '';
  location.hash = linkTo(server, (await response.json()).id);
});
$('reply-form').addEventListener('submit', async e => {
  e.preventDefault();
  const text = $('reply').value;
  $('reply').value = '';
  const sent = await call(on(at.of, `/incidents/${encodeURIComponent(at.incident)}/messages`), { text });
  if (!sent.ok) $('reply').value = text;
  $('panel-body').scrollTop = $('panel-body').scrollHeight;
  refresh();
});
$('add-form').addEventListener('submit', async e => {
  e.preventDefault();
  const name = $('new-name').value, response = await call('/hub/servers', { name, line: $('new-line').value });
  if (!response.ok) { $('add-message').textContent = await message(response); return; }
  $('new-name').value = $('new-line').value = '';
  $('add').close();
  // As soon as it is connected, the page shows what runs there.
  fresh = name;
  location.hash = link(name, 'watched');
});
$('watch-kind').addEventListener('change', showWatchParts);
$('watch-cancel').addEventListener('click', () => $('watch').close());
$('watch-form').addEventListener('submit', async e => {
  e.preventDefault();
  const kind = $('watch-kind').value, name = $('watch-name').value.trim(), server = at.server, button = $('watch-save');
  let change;
  if (kind === 'website') {
    const url = $('watch-url').value.trim();
    change = { websites: [{ name: name || (URL.canParse(url) ? new URL(url).host : ''), url, contains: $('watch-contains').value.trim(), service: $('watch-service').value }] };
  } else if (kind === 'backup') change = { backups: [{ name, path: $('watch-path').value.trim(), files: $('watch-files').value.split(',').map(f => f.trim()).filter(Boolean), maxAgeHours: Number($('watch-hours').value), recursive: $('watch-recursive').checked, testWith: $('watch-test').value }] };
  else if (kind === 'certificate') change = { certificates: [name] };
  else change = { services: [kind === 'container' ? `docker:${name}` : name] };
  button.disabled = true;
  button.textContent = 'Trying it…';
  $('watch-error').textContent = '';
  const wrong = await changeWatched(server, change);
  button.disabled = false;
  button.textContent = 'Try and save';
  $('watch-error').textContent = wrong;
  if (wrong) return;
  $('watch').close();
  refresh();
});
$('job-cancel').addEventListener('click', () => $('job').close());
$('job-form').addEventListener('submit', async e => {
  e.preventDefault();
  const minutes = id => Number($(`job-${id}`).value) * Number($(`job-${id}-unit`).value);
  const response = await call(on(at.server, '/jobs'), { text: JSON.stringify({ id: job?.id ?? '', name: $('job-name').value, everyMinutes: minutes('every'), lateMinutes: minutes('late') }) }).catch(() => null);
  $('job-error').textContent = response?.ok ? '' : response ? await message(response) : 'The server could not be asked. Try again.';
  if (!response?.ok) return;
  refresh();
  if (job) { $('job').close(); return; }
  // A new one still has to be told where to call.
  const how = await response.json();
  job = { id: how.id };
  $('job-title').textContent = `Now let "${how.name}" report`;
  showHow(how);
});
$('disk-cancel').addEventListener('click', () => $('disk').close());
$('disk-reset').addEventListener('click', () => saveDisk({ remove: [`disk:${disk.name}`] }));
$('disk-form').addEventListener('submit', e => {
  e.preventDefault();
  const number = id => $(id).value === '' ? null : Number($(id).value);
  saveDisk({ disks: [{ path: disk.name, enabled: true, percent: number('disk-percent'), freeGb: number('disk-free'), required: $('disk-required').checked }] });
});
$('memory-close').addEventListener('click', () => $('memory').close());
$('memory-export').addEventListener('click', exportMemory);
$('memory-import').addEventListener('click', importMemory);
$('memory-clean').addEventListener('click', cleanMemory);
$('memory-form').addEventListener('submit', e => e.preventDefault());
$('note-cancel').addEventListener('click', () => $('note').close());
$('note-form').addEventListener('submit', async e => {
  e.preventDefault();
  const response = await call(on(noteFor.server, noteFor.path), { text: $('note-text').value }).catch(() => null);
  if (!response?.ok) { $('note-error').textContent = response ? await message(response) : 'The server could not be asked. Try again.'; return; }
  $('note').close();
  refresh();
});
$('add-cancel').addEventListener('click', () => $('add').close());
$('updates-cancel').addEventListener('click', () => $('updates').close());
$('updates-form').addEventListener('submit', async e => {
  e.preventDefault();
  const servers = [...$('updates-list').querySelectorAll('input:checked')].map(i => i.value);
  if (servers.length === 0) { $('updates-error').textContent = 'Choose at least one server.'; return; }
  const response = await call('/hub/updates/start', { plan, servers });
  if (!response.ok) { $('updates-error').textContent = await message(response); return; }
  $('updates').close();
  refresh();
});
$('groups-cancel').addEventListener('click', () => $('groups').close());
$('groups-form').addEventListener('submit', async e => {
  e.preventDefault();
  for (const field of $('groups-list').querySelectorAll('input')) {
    if (field.value.trim() === (cardOf(field.dataset.server)?.group ?? '')) continue;
    const response = await call(`/hub/servers/${encodeURIComponent(field.dataset.server)}/group`, { text: field.value });
    if (!response.ok) { $('groups-error').textContent = await message(response); return; }
  }
  $('groups').close();
  refresh();
});
$('page-cancel').addEventListener('click', () => $('status-page').close());
$('page-form').addEventListener('submit', async e => {
  e.preventDefault();
  const sites = [...$('page-sites').children].filter(s => s.querySelector('input[type=checkbox]').checked).map(s => ({ server: s.dataset.server, site: s.dataset.site, label: s.lastElementChild.value }));
  await sendPage(editedPage ? `/status/${editedPage}` : '/status', { title: $('page-title').value, note: $('page-note').value, sites });
});
$('page-remove').addEventListener('click', async () => {
  if (confirm('Remove this page? Its address stops working for good, and its measurements are deleted.')) await sendPage(`/status/${editedPage}/remove`, {});
});
async function sendPage(path, body) {
  const response = await call(path, body);
  if (!response.ok) { $('page-error').textContent = await message(response); return; }
  $('status-page').close();
  await readPages();
  refresh();
}
$('task-form').addEventListener('change', showTaskParts);
$('task-cancel').addEventListener('click', () => $('task').close());
$('task-form').addEventListener('submit', async e => {
  e.preventDefault();
  const daily = $('task-form').elements['task-when'].value === 'at', kind = $('task-kind').value;
  const task = {
    name: $('task-name').value, kind, task: kind === '' ? $('task-text').value : '', report: $('task-report').checked,
    at: daily ? $('task-time').value : '', days: daily ? [...$('task-days').querySelectorAll('input:checked')].map(d => d.value) : [],
    everyMinutes: daily ? 0 : $('task-number').value * $('task-unit').value,
  };
  const response = await call(on(at.server, edited ? `/automations/${encodeURIComponent(edited)}` : '/automations'), { text: JSON.stringify(task) });
  if (!response.ok) { $('task-error').textContent = (await response.json().catch(() => ({}))).message ?? 'That did not work.'; return; }
  $('task').close();
  refresh();
});
const menu = open => { document.body.classList.toggle('menu-open', open); $('menu').setAttribute('aria-expanded', String(open)); };
$('menu').addEventListener('click', () => menu(true));
$('shade').addEventListener('click', () => menu(false));
addEventListener('keydown', e => {
  if (e.key !== 'Escape' || document.querySelector('dialog[open]')) return;
  if (document.body.classList.contains('menu-open')) menu(false);
  else if (at.incident) location.hash = link(at.server, at.tab);
});
addEventListener('hashchange', () => { menu(false); refresh(); });
$('logout').addEventListener('click', async () => { await call('/logout', {}); showLogin(); });
if (!isPhone) refresh();
