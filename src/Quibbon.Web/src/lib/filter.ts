// Which entries of a list fit what a person looks for.
import { isOpen, stateOf } from './text.ts';
import type { Change, Problem } from './types.ts';

export const periods = { '': 'Any date', today: 'Today', week: 'Last 7 days', month: 'Last 30 days', dates: 'Choose dates' } as const;
export type Period = keyof typeof periods;
/** from and to: days such as 2026-03-12, both included. Empty: no limit. */
export interface Wanted { text: string; type: string; period: Period; from: string; to: string }
/** What a filter needs to know of an entry. since and until are the same for what took no time. */
export interface Facts { since: number; until: number; type: string; text: string }

export const isOn = (w: Wanted) => !!(w.text.trim() || w.type || (w.period === 'dates' ? w.from || w.to : w.period));

/** The start of a day where the person is. A day can have 23 or 25 hours, so it is never counted in hours. */
const startOf = (at: Date, more = 0) => new Date(at.getFullYear(), at.getMonth(), at.getDate() + more).getTime();
function dayOf(text: string, more = 0) {
  const [, year, month, day] = /^(\d{4})-(\d\d)-(\d\d)$/.exec(text) ?? [];
  return year ? startOf(new Date(Number(year), Number(month) - 1, Number(day)), more) : null;
}

/** The first moment, and the first one after it. */
export function spanOf(w: Wanted, now = Date.now()): [number, number] {
  if (w.period === 'today') return [startOf(new Date(now)), Infinity];
  if (w.period === 'week' || w.period === 'month') return [startOf(new Date(now), w.period === 'week' ? -6 : -29), Infinity];
  if (w.period !== 'dates') return [-Infinity, Infinity];
  const [from, to] = w.from && w.to && w.from > w.to ? [w.to, w.from] : [w.from, w.to];
  return [dayOf(from) ?? -Infinity, dayOf(to, 1) ?? Infinity];
}

function numberOf(address: string) {
  const parts = address.split('.').map(Number);
  return parts.length === 4 && parts.every(p => p <= 255) ? parts.reduce((sum, p) => sum * 256 + p, 0) : null;
}

/** A whole address finds itself and the ranges it is in, but not a longer address that begins like it. */
function hasAddress(text: string, word: string, address: number) {
  for (let at = text.indexOf(word); at >= 0; at = text.indexOf(word, at + 1))
    if (!/[\d.]$/.test(text.slice(0, at)) && !/^(\d|\.\d)/.test(text.slice(at + word.length))) return true;
  for (const [, network, bits] of text.matchAll(/(\d+\.\d+\.\d+\.\d+)\/(\d{1,2})\b/g)) {
    const start = numberOf(network!), size = 2 ** (32 - Number(bits));
    if (start !== null && size >= 1 && Math.floor(start / size) === Math.floor(address / size)) return true;
  }
  return false;
}

/** Every word has to be there, in any order. */
export function hasWords(text: string, wanted: string) {
  const all = text.toLowerCase();
  return wanted.toLowerCase().split(/\s+/).filter(Boolean).every(word => {
    const address = /^\d+\.\d+\.\d+\.\d+$/.test(word) ? numberOf(word) : null;
    return address === null ? all.includes(word) : hasAddress(all, word, address);
  });
}

export function fits(f: Facts, w: Wanted, now = Date.now()) {
  const [from, to] = spanOf(w, now);
  return (!w.type || f.type === w.type) && f.until >= from && f.since < to && hasWords(f.text, w.text);
}

/** What a problem is about, as the server sorts them. */
export const topics: Record<string, string> = {
  attacks: 'Attacks', websites: 'Websites', services: 'Services and containers', load: 'CPU and memory', disks: 'Disks', backups: 'Backups and jobs', updates: 'Updates and reboots',
  applications: 'Databases and applications', security: 'Accounts, keys and ports', hardening: 'Hardening test', questions: 'Questions and tasks', other: 'Other',
};
/** A server with an older version does not say it for all of them. */
export const topicOf = (i: Problem) => i.topic && Object.hasOwn(topics, i.topic) ? i.topic : i.isAttack ? 'attacks' : i.isProblem === false ? 'questions' : 'other';

/** A problem fits each day on which it was there, not only the one on which it began. */
export function factsOf(i: Problem, now = Date.now(), server = ''): Facts {
  const since = Date.parse(i.openedAt ?? '') || 0;
  return { since, until: isOpen(i) ? now : Math.max(since, Date.parse(i.resolvedAt ?? '') || 0), type: topicOf(i), text: [i.title, i.attacker, i.details, stateOf(i), server].filter(Boolean).join('\n') };
}
export const factsOfChange = (c: Change): Facts => ({ since: Date.parse(c.at), until: Date.parse(c.lastAt), type: c.kind, text: [c.title, ...c.items].join('\n') });

/** The types that are there, in the order of their names in the list, for the person to choose from. The chosen one always stays. */
export function typesOf(names: Record<string, string>, all: Facts[], chosen: string): [string, string][] {
  const there = new Set(all.map(f => f.type)).add(chosen);
  there.delete('');
  return [...Object.entries(names).filter(([id]) => there.has(id)), ...[...there].filter(id => !Object.hasOwn(names, id)).map((id): [string, string] => [id, id])];
}

/** The latest, which are always fresh, with the older ones, which were read a while ago. */
export function withPast(latest: Problem[], past: Problem[] | null): Problem[] {
  if (!past || latest.length === 0) return latest;
  const known = new Map(past.map(i => [i.id, i])), fresh = new Set(latest.map(i => i.id)), oldest = Math.min(...latest.map(i => Date.parse(i.openedAt ?? '') || 0));
  // What is newer than the oldest of the latest, and not among them, was taken off the list meanwhile.
  return [...latest.map(i => ({ ...i, details: known.get(i.id)?.details })), ...past.filter(i => !fresh.has(i.id) && (Date.parse(i.openedAt ?? '') || 0) <= oldest)];
}
