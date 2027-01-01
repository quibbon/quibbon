// The list of what is watched on a server, from what its settings say, what was measured, and what a look around found.
import { percent, plain, size } from './text.ts';
import type { Backup, Found, Kind, State, WatchedDisk } from './types.ts';

export type Status = [Kind, string];
export interface Line {
  key: string; status: Status; isOn?: boolean; isAdded?: boolean; isFixed?: boolean; isOff?: boolean; canHide?: boolean; isFound?: boolean; isOther?: boolean; works?: boolean;
  url?: string; service?: string; note?: string; disk?: WatchedDisk; backup?: Backup; test?: Status | null; backupName?: string;
}

export const nameOf = (key: string) => key.slice(key.indexOf(':') + 1);
export const typeOf = (key: string) => key.startsWith('service:docker:') ? 'container' : key.slice(0, key.indexOf(':'));

const states: Record<string, Status> = { running: ['good', 'running'], stopped: ['bad', 'stopped'], stoppedOnPurpose: ['warn', 'stopped on purpose'], notFound: ['bad', 'not found'] };

/**
 * @param withRemoved Also what was removed from the list.
 * @param withOthers Also the services that do not look important.
 */
export function watchList(state: State, look: Found | undefined, withRemoved: boolean, withOthers = false): Line[] {
  const w = state.watched!, list: Line[] = [], watches = state.now?.watches ?? [];
  for (const s of w.services) {
    const at = state.now?.services.find(n => n.name === s.name)?.state;
    list.push({ key: `service:${s.name}`, isOn: true, isAdded: s.isAdded, status: states[at ?? ''] ?? ['quiet', at ?? 'not checked yet'] });
  }
  for (const s of w.websites) {
    const at = state.now?.websites.find(n => n.name === s.name);
    list.push({ key: `website:${s.name}`, isOn: true, isAdded: s.isAdded, url: s.url, status: !at ? ['quiet', 'not checked yet'] : at.up ? ['good', `${at.latencyMs} ms`] : ['bad', 'down'] });
  }
  // What an application, a backup or a certificate says about itself. The lines begin with what the name in the list says already.
  const watch = (id: string, before: string): Status => {
    const read = watches.filter(r => r.id === id || r.id.startsWith(`${id}:`)), wrong = read.flatMap(r => r.findings), lines = read.flatMap(r => r.lines);
    const problem = read.find(r => r.problem)?.problem;
    return wrong.length > 0 ? ['bad', wrong.map(f => f.title).join(', ')] : problem ? ['warn', `could not be read: ${problem}`] : lines.length === 0 ? ['quiet', 'not checked yet']
      : ['good', lines.map(l => l.startsWith(before) ? l.slice(before.length).replace(/^[:,]? /, '').replace(/^\*: /, '') : l).slice(0, 3).join(', ')];
  };
  // A test that is about to run says more than how the last one ended.
  const testOf = (name: string): Status => {
    const now = watches.find(r => r.id === `restore:${name}`)?.lines.find(l => /: (being tested now|the test starts soon)$/.test(l));
    return now ? ['quiet', now.slice(now.lastIndexOf(': ') + 2)] : watch(`restore:${name}`, `Restore of ${name}`);
  };
  for (const d of w.disks ?? []) list.push({ key: `disk:${d.name}`, isOn: d.isOn, disk: d, isAdded: d.isChosen, status: d.used == null ? [d.required ? 'bad' : 'warn', 'not there'] : ['quiet', `${percent(d.used)} used, ${size(d.free)} free`], note: d.isOn ? d.limit : 'not watched' });
  for (const k of w.kits ?? []) list.push({ key: `kit:${k.name}`, isOn: true, isFixed: !k.isAdded, isAdded: k.isAdded, note: k.title, status: watch(`kit:${k.name}`, k.name) });
  for (const c of w.certificates ?? []) list.push({ key: `certificate:${c.name}`, isOn: true, isAdded: c.isAdded, status: watch(`certificate:${c.name}`, `Certificate of ${c.name}`) });
  for (const b of w.backups ?? []) list.push({ key: `backup:${b.name}`, isOn: true, isAdded: b.isAdded, note: b.path, status: watch(`backup:${b.name}`, `Backup ${b.name}`), test: b.hasTest ? testOf(b.name) : null, backupName: b.name });
  for (const key of w.off) if (withRemoved || !w.hidden?.includes(key)) list.push({ key, isOff: true, canHide: !!w.hidden && !w.hidden.includes(key), status: ['quiet', 'not watched'] });
  const isNew = (key: string) => !list.some(e => e.key.toLowerCase() === key.toLowerCase());
  for (const s of look?.services ?? []) if (isNew(`service:${s}`)) list.push({ key: `service:${s}`, isFound: true, works: true, status: ['quiet', 'found, not watched'] });
  for (const s of look?.websites ?? []) if (isNew(`website:${s.name}`)) list.push({ key: `website:${s.name}`, isFound: true, works: s.works, url: s.url, service: s.service, status: [s.works ? 'quiet' : 'warn', s.text] });
  for (const k of look?.kits ?? []) if (isNew(`kit:${k.name}`)) list.push({ key: `kit:${k.name}`, isFound: true, works: true, note: k.title, status: ['quiet', 'found, not watched'] });
  for (const b of look?.backups ?? []) if (isNew(`backup:${b.backup.name}`)) list.push({ key: `backup:${b.backup.name}`, isFound: true, works: b.isRecent, backup: b.backup, note: b.backup.path, status: [b.isRecent ? 'quiet' : 'warn', b.text] });
  if (withOthers) for (const s of look?.others ?? []) if (isNew(`service:${s.name}`)) list.push({ key: `service:${s.name}`, isFound: true, isOther: true, note: s.title === s.name ? '' : s.title, status: ['quiet', s.isOfSystem ? 'part of the system' : 'running, not watched'] });
  // The same place whether watched or not.
  const order = ['service', 'container', 'website', 'certificate', 'kit', 'disk', 'backup'];
  const rank = (e: Line) => `${e.isOther ? e.status[1] === 'part of the system' ? 2 : 1 : 0} ${order.indexOf(typeOf(e.key))} ${nameOf(e.key).toLowerCase()}`;
  return list.sort((a, b) => rank(a) < rank(b) ? -1 : 1);
}

export type Picks = Record<string, boolean>;
export const isPicked = (picks: Picks, e: Line) => picks[e.key] ?? !!e.isOn;
export const changedLines = (list: Line[], picks: Picks) => list.filter(e => isPicked(picks, e) !== !!e.isOn);

/** What to send for the ticks that were changed. */
export function changeOf(state: State, list: Line[], picks: Picks) {
  const all = changedLines(list, picks), chosen = all.filter(e => !e.disk), added = chosen.filter(e => e.isFound);
  const disks = all.filter(e => e.disk).map(e => ({ path: e.disk!.name, enabled: !e.isOn, percent: e.disk!.percent, freeGb: e.disk!.freeGb, required: e.disk!.required }));
  const named = (kind: string) => added.filter(e => e.key.startsWith(kind)).map(e => nameOf(e.key));
  const services = named('service:'), restore = chosen.filter(e => e.isOff).map(e => e.key), remove = chosen.filter(e => e.isOn).map(e => e.key);
  const watched = (service = '') => services.includes(service) || restore.includes(`service:${service}`) || state.watched!.services.some(s => s.name === service) && !remove.includes(`service:${service}`);
  return {
    services, restore, remove, disks, kits: named('kit:'), backups: added.filter(e => e.backup).map(e => e.backup),
    websites: added.filter(e => e.url).map(e => ({ name: nameOf(e.key), url: e.url, service: watched(e.service) ? e.service : '' })),
  };
}

export const titleOf = (e: Line) => plain(nameOf(e.key));
