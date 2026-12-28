// What the overview of all servers shows from the past. Every server has to be asked for it, so it is kept for a while.
import { app, call, isPhone, on } from './app.svelte.ts';
import type { Card, Change, Hour } from './types.ts';

class Kept<T> {
  of = $state.raw<Record<string, T>>({});
  private read: Record<string, number> = {};
  private path: string;
  private minutes: number;
  constructor(path: string, minutes: number) { this.path = path; this.minutes = minutes; }
  ask(servers: Card[]) {
    if (isPhone) return;
    for (const { name } of servers.filter(s => s.online)) {
      if (Date.now() - (this.read[name] ?? 0) < this.minutes * 60000) continue;
      this.read[name] = Date.now();
      // An older server does not know this, and is not asked again soon.
      call(on(name, this.path)).then(async r => { if (!r.ok) return; const got: T = await r.json(); this.of = { ...this.of, [name]: got }; }).catch(() => { this.read[name] = Date.now() - (this.minutes - 1) * 60000; });
    }
  }
}
export const changes = new Kept<Change[]>('/timeline', 5);
export const hours = new Kept<Hour[]>('/trends', 60);

export interface Day { checks: number; up: number }
/** The last 30 days of one website, as its own server measured them. The oldest comes first. */
export function daysOf(list: Hour[] | undefined, site: string, now = app.now): Day[] {
  const start = new Date(now);
  start.setHours(0, 0, 0, 0);
  const days: Day[] = Array.from({ length: 30 }, () => ({ checks: 0, up: 0 }));
  for (const h of list ?? []) {
    const s = h.websites[site], at = new Date(h.at);
    if (!s) continue;
    at.setHours(0, 0, 0, 0);
    // Rounded, because a day with a change of the clock is an hour longer or shorter.
    const day = days[29 - Math.round((start.getTime() - at.getTime()) / 864e5)];
    if (day) { day.checks += s.checks; day.up += s.up; }
  }
  return days;
}
