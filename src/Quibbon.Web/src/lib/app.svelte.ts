// What the page knows, and where the person is. It is asked for again every three seconds.
import { tick } from 'svelte';
import { forClients, isOpen, labelOf, toBase64Url } from './text.ts';
import type { Card, Change, Fleet, Hour, Incident, Problem, State } from './types.ts';

export const product = document.title;
export const source = document.querySelector<HTMLMetaElement>('meta[name=source]')?.content ?? '';
/** The same page is the app on a phone. There one can look, ask, and decide on proposals, and nothing else exists. */
export const isPhone = document.body.classList.contains('phone');
/** And the page at the address for clients, where one signs in with a passkey only. */
export const isEntrance = document.body.classList.contains('client');

export const tabs = { overview: 'Overview', problems: 'Problems', changes: 'Changes', tasks: 'Tasks', watched: 'Watched', messages: 'Messages', safety: 'Safety' } as const;
export type Tab = keyof typeof tabs;
/** What belongs to no single server. Those marked with true are also there without a hub. */
const ofTeam = ['pages', 'week'];
const common: Record<string, boolean> = { overview: false, problems: false, pages: !isPhone, week: !isPhone, people: !isPhone, settings: isPhone };

export interface Place { server: string; tab: string; of: string; incident: string }
export const periods = { hour: ['Last hour', 1], day: ['24 hours', 24], week: ['7 days', 7 * 24], month: ['30 days', 30 * 24] } as const;
export type Period = keyof typeof periods;

class App {
  /** Null until the first answer. */
  isSignedIn = $state<boolean | null>(null);
  isOffline = $state(false);
  isMenuOpen = $state(false);
  now = $state(Date.now());
  at = $state.raw<Place>({ server: '', tab: 'overview', of: '', incident: '' });
  fleet = $state.raw<Fleet>({ isHub: false, id: '', port: 0, waiting: 0, updates: null, servers: [] });
  /** Of the server of this page. Null when it is away. */
  state = $state.raw<State | null>(null);
  incident = $state.raw<Incident | null>(null);
  /** Null: the server did not answer. */
  timeline = $state.raw<Change[] | null>(null);
  /** All problems that the server of this page keeps, for the filters. The state has only the latest. Null: not read, or an older server. */
  past = $state.raw<Problem[] | null>(null);
  trends = $state.raw<{ server: string; read: number; hours: Hour[] } | null>(null);
  period = $state<Period>('hour');
  /** The server that was just added: what runs there is offered at once. */
  fresh = $state('');

  card = $derived(this.fleet.servers.find(s => s.name === this.at.server));
  me = $derived(this.fleet.me);
  /** The server checks this again for everything. Here it only decides which buttons there are. */
  mayAct = $derived(!!this.me && this.me.role !== 'viewer');
  isAdmin = $derived(this.me?.role === 'administrator');
  /** Somebody of a client, who sees only some of the servers and nothing of the hub. */
  isClient = $derived(this.me?.isClient === true);
  /** What waits, in words that fit who reads them. */
  say = (text: string) => this.isClient ? forClients(text) : text;
  version = $derived(this.fleet.version ?? this.fleet.servers[0]?.version ?? '');
  isFleet = $derived(this.at.server === 'fleet');
  waiting = $derived(this.fleet.waiting + this.fleet.servers.reduce((sum, s) => sum + s.waiting, 0));
  title = $derived(this.isFleet ? 'All servers' : this.card ? labelOf(this.card) : '');
}
export const app = new App();

export const cardOf = (name: string) => app.fleet.servers.find(s => s.name === name);
/** The clients that have a server. */
export const clientsNow = () => app.me?.isForCustomers ? [] : [...new Map(app.fleet.servers.flatMap(s => s.client ? [[s.client.id, s.client] as const] : [])).values()];
/** Whose servers a question is about, that names no server. */
export const whose = (client = '') => client ? `the servers of ${clientsNow().find(c => c.id === client)?.name ?? 'a client'}` : clientsNow().length > 0 ? 'your own servers' : 'all servers';
export const nameOf = (server: string) => server === 'fleet' ? 'all servers' : cardOf(server) ? labelOf(cardOf(server)!) : server;
/** A server that belongs to the client alone: it wants the signature of its owners, and not the word of this hub. */
export const signs = (name: string) => isEntrance && cardOf(name)?.signs === true;
export const isManaged = (name: string) => name === 'fleet' || cardOf(name)?.managed === true;
/** To ask the AI, and to decide on proposals. */
export const mayAct = (name: string) => signs(name) ? app.me?.mayApprove === true : app.mayAct && isManaged(name);
export const paletteText = () => app.mayAct ? 'Ask the AI, or jump to a server' : 'Jump to a server or a page';
/** To do something about what happens on the server. */
export const mayChange = (card: Card) => signs(card.name) ? app.me?.mayApprove === true : card.managed && !isPhone && app.mayAct;
/** To decide what is watched and what is told. */
export const mayManage = (card: Card) => mayChange(card) && (signs(card.name) ? app.me?.isOwner === true : app.isAdmin);

export const link = (server: string, tab = 'overview', of = '', incident = '') => '#' + [server, tab, ...(incident ? [of, incident] : [])].map(encodeURIComponent).join('/');
/** An investigation, with the way back to this page. */
export const linkTo = (of: string, incident: string) => link(app.at.server, app.at.tab, of, incident);
export const go = (address: string) => { location.hash = address; };
export const home = () => link(app.fleet.isHub ? 'fleet' : 'local');

function readAddress(fleet: Fleet): Place {
  const [server = '', tab = 'overview', of = '', incident = ''] = location.hash.slice(1).split('/').map(p => { try { return decodeURIComponent(p); } catch { return ''; } });
  if (server === 'fleet' && tab in common && (fleet.isHub || common[tab]) && !(fleet.me?.isClient && ofTeam.includes(tab))) return { server, tab, of, incident };
  const isKnown = fleet.servers.some(s => s.name === server);
  const start = fleet.isHub ? 'fleet' : 'local';
  return { server: isKnown ? server : start, tab: isKnown && tab in tabs ? tab : 'overview', of, incident };
}

/** What waits for a signature, while the person is on the approval page. It stays in this tab. */
export interface Order { path: string; body: { text?: string }; number: string; back: string }
const orderKey = 'quibbon-order';
/** Once, so that nothing is sent twice. */
export function takeOrder(): Order | null {
  const kept = sessionStorage.getItem(orderKey);
  sessionStorage.removeItem(orderKey);
  try { return kept ? JSON.parse(kept) : null; } catch { return null; }
}

/** To the approval page, with what the server would do. The address of that page is from the hub, and never from the server. Nobody comes back to the caller. */
const leaveToSign = (path: string, body: Order['body'], asked: { number: string }) => leave('', asked, { path, body, number: asked.number, back: location.hash });

/** @param kind What the approval page is to do with it. Nothing: approve or decline. */
export function leave(kind: '' | 'people' | 'add' | 'code', asked: unknown, order: Order): Promise<never> {
  sessionStorage.setItem(orderKey, JSON.stringify(order));
  clearTimeout(timer);
  turn++;
  // Whoever goes back with the browser finds the page as if nothing had been pressed.
  addEventListener('pageshow', e => { if (e.persisted) location.reload(); });
  location.assign(`${app.me!.approvalPage}/#${kind && `${kind}/`}${toBase64Url(JSON.stringify(asked))}`);
  return new Promise(() => {});
}

export async function call(path: string, body?: unknown): Promise<Response> {
  const server = body === undefined ? null : /^\/servers\/([^/]+)(?=\/(?!signed\/))/.exec(path);
  if (server && signs(decodeURIComponent(server[1]!))) path = `${server[0]}/signed${path.slice(server[0].length)}`;
  const response = await fetch('/api' + path, body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  if (response.status === 401 && !['/login', '/join'].includes(path) && !/^\/(phone|client)\//.test(path)) { signOut(); throw new Error('Signed out'); }
  if (response.status === 428 && app.me?.approvalPage) return leaveToSign(path, body as Order['body'], await response.json());
  return response;
}
export const on = (server: string, path: string) => `/servers/${encodeURIComponent(server)}${path}`;
/** @param otherwise What to say when the server gives no reason. */
export const message = async (response: Response, otherwise = 'That did not work. The service log has the details.'): Promise<string> => (await response.json().catch(() => ({}))).message ?? otherwise;
export const noAnswer = 'The server could not be asked. Try again.';

let timer = 0, turn = 0, loaded = '', timelineOf = '', timelineRead = 0, pastOf = '', pastRead = 0;

/** Something was done, so the older problems are read again. */
export const forgetPast = () => { pastRead = 0; };

export function signOut() {
  clearTimeout(timer);
  turn++;
  app.isSignedIn = false;
}

/** After an update, this page is the old one. A person who is writing something finishes that first. */
const isWriting = () => !!document.querySelector('dialog[open]') || [...document.querySelectorAll<HTMLInputElement>('input, textarea')].some(i => i.value && !['checkbox', 'radio', 'time'].includes(i.type));

export async function refresh() {
  clearTimeout(timer);
  // A slow answer for the page before must not replace this one.
  const mine = ++turn;
  try {
    const list = await call('/servers');
    if (!list.ok) throw new Error(String(list.status));
    const fleet: Fleet = await list.json();
    if (mine !== turn) return;
    const version = fleet.version ?? fleet.servers[0]?.version ?? '';
    if (loaded && version && loaded !== version && !isWriting()) return location.reload();
    loaded ||= version;

    const at = readAddress(fleet), asked = at.server === 'fleet' && !fleet.isHub ? 'local' : at.server;
    // What was asked about all servers is not for clients.
    // Neither is a server into which its customer does not let the team look.
    const isClosed = fleet.servers.find(s => s.name === asked)?.isClosed === true, isNone = isClosed || asked === 'fleet' && fleet.me?.isClient === true;
    const response = isNone ? null : await call(on(asked, '/state')), state: State | null = response?.ok ? await response.json() : null;
    if (mine !== turn) return;
    if (response && state === null && fleet.servers.find(s => s.name === asked)?.online !== false) throw new Error(String(response.status));
    // An older server, or one where it is switched off, has none.
    if (at.tab === 'changes' && !state?.hasTimeline) at.tab = 'overview';

    const isServer = at.server !== 'fleet', isLong = isServer && at.tab === 'overview' && app.period !== 'hour' && !!state?.hasTrends;
    let trends = isLong && app.trends?.server === at.server && Date.now() - app.trends.read < 5 * 60000 ? app.trends : null;
    if (isLong && !trends) {
      const answer = await call(on(at.server, '/trends'));
      if (answer.ok) trends = { server: at.server, read: Date.now(), hours: await answer.json() };
    }
    // The page of the changes is always new. The marks in the charts may be a minute old.
    let timeline = timelineOf === at.server ? app.timeline : null;
    if (isServer && state?.hasTimeline && (at.tab === 'changes' || (at.tab === 'overview' && (timelineOf !== at.server || Date.now() - timelineRead > 60000)))) {
      const answer = await call(on(at.server, '/timeline'));
      timeline = answer.ok ? await answer.json() : null;
      if (mine !== turn) return;
      [timelineOf, timelineRead] = [at.server, Date.now()];
    }
    // What is new is in the state, so the older ones may be a minute old.
    let past = pastOf === at.server ? app.past : null;
    if (isServer && !at.incident && state?.hasAllIncidents && (at.tab === 'problems' || at.tab === 'changes') && (!past || Date.now() - pastRead > 60000)) {
      const read = Date.now(), answer = await call(on(at.server, '/incidents'));
      if (answer.ok) past = await answer.json();
      if (mine !== turn) return;
      [pastOf, pastRead] = [at.server, read];
    }
    let incident: Incident | null = null;
    if (at.incident && (at.of === 'fleet' ? fleet.isHub : fleet.servers.some(s => s.name === at.of))) {
      const answer = await call(on(at.of, `/incidents/${encodeURIComponent(at.incident)}`));
      if (mine !== turn) return;
      if (answer.status === 404) return go(link(at.server, at.tab));
      incident = answer.ok ? await answer.json() : app.incident?.id === at.incident ? app.incident : null;
    } else at.incident = '';
    if (mine !== turn) return;

    const isElsewhere = (['server', 'tab', 'incident'] as const).some(k => at[k] !== app.at[k]);
    Object.assign(app, { now: Date.now(), fleet, state, timeline, past, trends, incident, at: isElsewhere || at.of !== app.at.of ? at : app.at, isSignedIn: true, isOffline: false });
    if (isElsewhere) { await tick(); scrollTo(0, 0); }
  } catch {
    if (mine !== turn) return;
    if (!app.isSignedIn) { app.isSignedIn = false; return; }
    app.isOffline = true;
  }
  if (mine === turn) timer = window.setTimeout(refresh, 3000);
}

/** All open problems, also of the other servers. What waits for a person comes first, then the newest. */
export function openProblems() {
  const own = app.fleet.isHub && app.isFleet ? (app.state?.incidents ?? []).filter(isOpen).map(i => ({ ...i, of: 'fleet' })) : [];
  return [...own, ...app.fleet.servers.flatMap(s => (s.problems ?? []).map(i => ({ ...i, of: s.name })))];
}
export const isGrouped = () => app.fleet.servers.some(s => s.group);
/** The servers under the names of their groups. Those without one come last. */
export function inGroups(): [string, Card[]][] {
  const names = [...new Set(app.fleet.servers.map(s => s.group ?? ''))].sort((a, b) => Number(a === '') - Number(b === '') || a.localeCompare(b));
  return names.map(n => [n, app.fleet.servers.filter(s => (s.group ?? '') === n)]);
}
