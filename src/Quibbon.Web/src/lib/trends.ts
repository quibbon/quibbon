// The charts of a longer time: one value for each hour, also for those in which the server was off.
import type { Hour } from './types.ts';

const HOUR = 36e5;
type Line = (number | null)[];
export interface Long { times: number[]; cpu: Line; highestCpu: Line; memory: Line; in: Line; out: Line; highestTraffic: number; disks: { name: string; values: Line }[]; sites: { name: string; up: number; ms: number | null }[] }

/** Null: there is not enough to show yet. */
export function longTime(hours: Hour[], howMany: number, now = Date.now()): Long | null {
  const end = Math.floor(now / HOUR) * HOUR, known = new Map(hours.map(h => [Date.parse(h.at), h]));
  const first = Math.max(end - (howMany - 1) * HOUR, Date.parse(hours[0]?.at ?? '') || end);
  const times = Array.from({ length: Math.round((end - first) / HOUR) + 1 }, (_, i) => first + i * HOUR), rows = times.map(t => known.get(t)), shown = rows.filter(r => r !== undefined);
  const newest = shown.at(-1);
  if (shown.length < 2 || !newest) return null;
  const values = (pick: (h: Hour) => number | null | undefined): Line => rows.map(r => r ? pick(r) ?? null : null);
  const full = (h: Hour, name: string) => { const d = h.disks[name]; return d ? d.usedBytes / d.totalBytes * 100 : null; };
  // Four lines can be told apart. The others are in the figures above.
  const disks = Object.keys(newest.disks).sort((a, b) => full(newest, b)! - full(newest, a)!).slice(0, 4).sort();
  const sites = Object.keys(newest.websites).map(name => {
    const all = shown.map(r => r.websites[name]).filter(s => s !== undefined), checks = all.reduce((sum, s) => sum + s.checks, 0), up = all.reduce((sum, s) => sum + s.up, 0);
    return { name, up: checks > 0 ? up / checks : 1, ms: up > 0 ? all.reduce((sum, s) => sum + s.ms * s.up, 0) / up : null };
  });
  return { times, cpu: values(r => r.cpu), highestCpu: values(r => r.highestCpu), memory: values(r => r.memory), in: values(r => r.networkIn), out: values(r => r.networkOut),
    highestTraffic: Math.max(1024, ...shown.flatMap(r => [r.networkIn, r.networkOut])), disks: disks.map(name => ({ name, values: values(r => full(r, name)) })), sites };
}
