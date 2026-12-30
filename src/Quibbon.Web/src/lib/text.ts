// Words and numbers.
import type { Card, IncidentState, Kind, Problem } from './types.ts';

export const time = (value: string | number) => new Date(value).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
export const clock = (value: string | number) => new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
export const percent = (value: number) => `${Math.round(value)}%`;
export const size = (bytes: number) => bytes >= 2 ** 40 ? `${(bytes / 2 ** 40).toFixed(1)} TB` : bytes >= 2 ** 30 ? `${(bytes / 2 ** 30).toFixed(bytes >= 2 ** 34 ? 0 : 1)} GB` : bytes >= 2 ** 20 ? `${(bytes / 2 ** 20).toFixed(1)} MB` : `${Math.round(bytes / 1024)} KB`;
export const speed = (bytes: number) => `${size(bytes)}/s`;
export const count = (n: number, one: string, many = one + 's') => `${n} ${n === 1 ? one : many}`;
export const about = (n: number) => (n < 1000 ? n : Number(n.toPrecision(3))).toLocaleString('en');
/** A date without a time, such as 2027-01-01, which is the same day everywhere. */
export const day = (value: string) => new Date(`${value}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' });
export const millions = (n: number) => (n / 1e6).toLocaleString('en', { maximumFractionDigits: n < 1e6 ? 3 : 1 });
export const capital = (word: string) => word.charAt(0).toUpperCase() + word.slice(1);
export const times = (minutes: number) => minutes % 1440 === 0 ? count(minutes / 1440, 'day') : minutes % 60 === 0 ? count(minutes / 60, 'hour') : count(minutes, 'minute');
/** Without the mark of a container in front. */
export const plain = (name: string) => name.replace(/^docker:/, '');

export function since(value: string, now = Date.now()) {
  const minutes = Math.max(0, Math.round((now - Date.parse(value)) / 60000));
  return minutes < 1 ? 'now' : minutes < 60 ? `${minutes} min ago` : minutes < 48 * 60 ? `${Math.round(minutes / 60)} h ago` : `${Math.round(minutes / 1440)} days ago`;
}

export const stateText: Record<IncidentState, string> = {
  queued: 'Waiting to be investigated', investigating: 'Investigating…', waitingForApproval: 'Waiting for your approval',
  verifying: 'Checking whether it helped', needsYou: 'Needs you', answered: 'Answered', resolved: 'Resolved',
};
/** Who found out what it is. Nothing for a question, and for a server with an older version. */
export const identifiedOf = (i: Problem) => i.identifiedBy === 'rules' ? 'Identified by rules' : i.identifiedBy === 'ai' ? 'Identified by AI' : i.identifiedBy === 'nobody' ? 'Not identified yet' : '';
export const waits = (i: Problem) => (i.state === 'waitingForApproval' || i.state === 'needsYou') && !i.isSilent;
export const isOpen = (i: Problem) => i.state !== 'resolved' && i.state !== 'answered';
export const isBusy = (i: Problem) => i.state === 'queued' || i.state === 'investigating';
export const canIgnore = (i: Problem) => !!i.canIgnore && ['needsYou', 'waitingForApproval', 'verifying'].includes(i.state);
/** What was over a week ago is only in the way. */
export const isLately = (i: Problem, now = Date.now()) => now - Date.parse(i.resolvedAt ?? i.openedAt ?? '') < 7 * 24 * 36e5;
export const stateOf = (i: Problem) => i.state === 'resolved' && i.isQuietNow ? 'The attacker is quiet' : i.state === 'resolved' && i.isIgnored ? 'Ignored' : i.state === 'needsYou' && i.mayEndSoon ? 'May come back by itself' : stateText[i.state];
/** Clients only look, so nothing asks them to act. */
export const forClients = (text: string) => text.replace('your approval', 'approval').replace(/\b(needs?) you\b/i, '$1 a person');
export const kindOf = (i: Problem): Kind => waits(i) ? 'warn' : i.state === 'resolved' ? 'good' : 'quiet';

export const labelOf = (s: Card) => s.name === 'local' ? s.machine ?? 'This server' : s.name;

export function health(s: Card, now = Date.now()): { kind: Kind; text: string; short: string } {
  if (!s.online) return { kind: 'bad', text: s.version ? `offline, last seen ${since(s.lastSeen, now)}` : 'not connected yet', short: 'Offline' };
  if (s.isClosed) return { kind: 'quiet', text: 'connected', short: 'Connected' };
  if (s.waiting > 0) return { kind: 'warn', text: s.waiting === 1 ? '1 problem needs you' : `${s.waiting} problems need you`, short: 'Needs you' };
  return s.open > 0 ? { kind: 'quiet', text: count(s.open, 'open problem'), short: count(s.open, 'open problem') } : { kind: 'good', text: 'all fine', short: 'All fine' };
}

/** For addresses: base64url of UTF-8. */
export const toBase64Url = (text: string) => btoa(Array.from(new TextEncoder().encode(text), b => String.fromCharCode(b)).join('')).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
/** @throws When it is something else. */
export const fromBase64Url = (text: string) => new TextDecoder('utf-8', { fatal: true }).decode(Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0)));
