import assert from 'node:assert/strict';
import { test } from 'node:test';
import { deviceName } from './passkey.ts';
import { factsOf, fits, hasWords, isOn, topics, typesOf, withPast, type Wanted } from './filter.ts';
import { guidePage } from './guide.ts';
import { clientRoleOf, clientRoles, codeIn, deviceCodeIn, rightsOf, type ClientRole } from './roles.ts';
import { blocks, pieces } from './prose.ts';
import { about, canIgnore, forClients, fromBase64Url, health, percent, since, size, stateOf, times, toBase64Url, waits } from './text.ts';
import { longTime } from './trends.ts';
import type { Card, Found, Hour, Problem, State } from './types.ts';
import { changeOf, watchList } from './watched.ts';

const now = Date.parse('2026-03-12T12:00:00Z'), ago = (minutes: number) => new Date(now - minutes * 60000).toISOString();

test('numbers and times read like words', () => {
  assert.deepEqual([since(ago(0), now), since(ago(59), now), since(ago(120), now), since(ago(60 * 72), now)], ['now', '59 min ago', '2 h ago', '3 days ago']);
  assert.deepEqual([size(14 * 2 ** 30), size(71 * 2 ** 30), size(1.5 * 2 ** 40), size(2048)], ['14.0 GB', '71 GB', '1.5 TB', '2 KB']);
  assert.deepEqual([times(1440), times(120), times(45), percent(54.4), about(123456)], ['1 day', '2 hours', '45 minutes', '54%', '123,000']);
});

test('a silent problem does not wait for a person', () => {
  const problem: Problem = { id: '1', title: 'x', state: 'needsYou', canIgnore: true };
  assert.equal(waits(problem), true);
  assert.equal(waits({ ...problem, isSilent: true }), false);
  assert.equal(canIgnore({ ...problem, state: 'investigating' }), false);
  assert.equal(stateOf({ ...problem, state: 'resolved', isIgnored: true }), 'Ignored');
  assert.equal(stateOf({ ...problem, mayEndSoon: true }), 'May come back by itself');
});

test('a passkey is first called after where it was made', () => {
  assert.deepEqual(['Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)', 'Mozilla/5.0 (Linux; Android 15; Pixel 9)', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)', 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)', 'Mozilla/5.0 (X11; Linux x86_64)', ''].map(deviceName),
    ['Made on iPhone', 'Made on Android phone', 'Made on Windows PC', 'Made on Mac', 'Made on Linux PC', 'My passkey']);
});

test('an invitation and the code of a device are two things', () => {
  const code = '00112233445566778899aabbccddeeff', links = [`#join/${code}`, `#device/${code}`, `#device/${code}0`, '#device/', `#fleet/#device/${code}`];
  assert.deepEqual(links.map(codeIn), [code, '', '', '', '']);
  assert.deepEqual(links.map(deviceCodeIn), ['', code, '', '', '']);
});

test('the guide becomes a page without a script', () => {
  const page = guidePage('# A & B\n\nOne\ntwo **three**.\n\n- a\n- <b>\n\n1. x\n2. y\n');
  for (const part of ['<h1>A &amp; B</h1>', '<p>One two <b>three</b>.</p>', '<ul><li>a</li><li>&lt;b&gt;</li></ul>', '<ol><li>x</li><li>y</li></ol>']) assert.ok(page.includes(part), part);
  assert.ok(!/<script|style=| on[a-z]+=/.test(page));
  for (const other of ['a `b`', '[a](b)', '### c', '- a\n  b']) assert.throws(() => guidePage(other), other);
});

test('nothing asks a client to act', () => {
  assert.deepEqual(['Waiting for your approval', 'Needs you', '3 problems need you', 'All fine'].map(forClients), ['Waiting for approval', 'Needs a person', '3 problems need a person', 'All fine']);
});

test('an offline server is never fine', () => {
  const card = { online: false, version: '1', lastSeen: ago(5), waiting: 0, open: 0 } as Card;
  assert.deepEqual([health(card, now).kind, health(card, now).text], ['bad', 'offline, last seen 5 min ago']);
  assert.equal(health({ ...card, online: true }, now).kind, 'good');
  assert.equal(health({ ...card, online: true, waiting: 2 }, now).kind, 'warn');
});

test('what the AI wrote becomes blocks, and HTML stays text', () => {
  assert.deepEqual(blocks('## Why\nIt is full.\n\n1. Look\n2. Clean\n   slowly\n- other\n```\nrm x\n```').map(b => [b.kind, b.lines]),
    [['p', ['Why\nIt is full.']], ['ol', ['Look', 'Clean\nslowly']], ['ul', ['other']], ['code', ['rm x']]]);
  assert.deepEqual(pieces("**Run** 'sudo ls' or `df`: <img src=x onerror=alert(1)> [a](http://b)").map(p => [p.kind, p.text]),
    [['bold', 'Run'], ['text', ' '], ['code', 'sudo ls'], ['text', ' or '], ['code', 'df'], ['text', ': <img src=x onerror=alert(1)> [a](http://b)']]);
});

test('an hour without a measurement is a gap', () => {
  const hour = (back: number): Hour => ({ at: new Date(now - back * 36e5).toISOString(), cpu: back, highestCpu: 50, memory: 40, networkIn: 5000, networkOut: 1, disks: { '/': { usedBytes: 1, totalBytes: 4 } }, websites: { a: { checks: 10, up: back === 3 ? 0 : 10, ms: 100 } } });
  const long = longTime([hour(3), hour(1), hour(0)], 24, now)!;
  assert.deepEqual(long.cpu, [3, null, 1, 0]);
  assert.deepEqual(long.disks, [{ name: '/', values: [25, null, 25, 25] }]);
  assert.deepEqual(long.sites, [{ name: 'a', up: 20 / 30, ms: 100 }]);
  assert.equal(longTime([hour(0)], 24, now), null);
});

test('the changes of the watch list say what is new, back, and gone', () => {
  const state = { now: null, watched: { mayChange: true, services: [{ name: 'nginx', isAdded: false }, { name: 'docker:shop', isAdded: true }], websites: [], off: ['service:cron', 'service:cups'], hidden: ['service:cups'],
    disks: [{ name: '/', isOn: true, free: 1, used: 50, percent: 90, usual: 90, limit: 'at most 90%', isChosen: false }] } } as unknown as State;
  const look: Found = { services: ['nginx', 'redis'], websites: [{ name: 'a.example', url: 'https://a.example/', service: 'redis', works: true, text: '' }, { name: 'b.example', url: 'https://b.example/', service: 'mysql', works: true, text: '' }] };
  const list = watchList(state, look, false);
  assert.deepEqual(list.map(e => e.key), ['service:cron', 'service:nginx', 'service:redis', 'service:docker:shop', 'website:a.example', 'website:b.example', 'disk:/']);
  const more = watchList(state, { ...look, others: [{ name: 'Dhcp', title: 'DHCP Client', isOfSystem: true }, { name: 'REDIS', title: 'x' }, { name: 'Agent', title: 'Agent' }] }, false, true).filter(e => e.isOther);
  assert.deepEqual(more.map(e => [e.key, e.note, !!e.works]), [['service:Agent', '', false], ['service:Dhcp', 'DHCP Client', false]], 'only when asked for, last, without what is found anyway, and never ticked by itself');
  assert.equal(watchList(state, look, true).some(e => e.key === 'service:cups'), true);
  const change = changeOf(state, list, { 'service:nginx': false, 'service:redis': true, 'service:cron': true, 'website:a.example': true, 'website:b.example': true, 'disk:/': false, 'service:docker:shop': true });
  assert.deepEqual([change.services, change.restore, change.remove], [['redis'], ['service:cron'], ['service:nginx']]);
  assert.deepEqual(change.websites.map(w => [w.name, w.service]), [['a.example', 'redis'], ['b.example', '']]);
  assert.deepEqual(change.disks.map(d => [d.path, d.enabled, d.percent]), [['/', false, 90]]);
});

test('what goes to the approval page comes back as it was', () => {
  const text = JSON.stringify({ text: 'Neustart: März 🟢 >>> ???', n: 1 }), sent = toBase64Url(text);
  assert.match(sent, /^[A-Za-z0-9_-]+$/);
  assert.equal(fromBase64Url(sent), text);
  assert.throws(() => fromBase64Url('%%%'));
});

test('an owner may also approve, and an account from before keeps what it had', () => {
  for (const role of Object.keys(clientRoles) as ClientRole[]) { const { may, isOwner } = rightsOf(role); assert.equal(clientRoleOf({ mayApprove: may, isOwner }), role); }
  assert.deepEqual([clientRoleOf({}), clientRoleOf({ mayApprove: true })], ['look', 'approve']);
});

test('a filter finds by words, addresses and the ranges they are in', () => {
  assert.ok(hasWords('Possible attack from 203.0.113.4: SSH', 'ssh 203.0.113.4'));
  assert.ok(hasWords('Possible attack from 203.0.113.0/24: SSH', '203.0.113.77'));
  assert.ok(hasWords('from 203.0.113.45', '203.0.113.'), 'the beginning of an address');
  assert.ok(hasWords('from 2001:DB8::7', '2001:db8::7'));
  assert.ok(hasWords('It came from 203.0.113.4.', '203.0.113.4'));
  for (const [text, words] of [['from 203.0.113.45', '203.0.113.4'], ['from 1203.0.113.4', '203.0.113.4'], ['from 203.0.113.0/24', '203.0.114.1'], ['Service nginx', 'nginx ssh']] as const) assert.ok(!hasWords(text, words), text);
});

test('a filter by date takes whole days, and a problem fits each day on which it was there', () => {
  const at = (day: number, hour: number) => new Date(2026, 2, day, hour).toISOString(), noon = new Date(2026, 2, 12, 12).getTime();
  const wanted = (more: Partial<Wanted>): Wanted => ({ text: '', type: '', period: '', from: '', to: '', ...more }), days = (from: string, to: string) => wanted({ period: 'dates', from, to });
  const night: Problem = { id: '1', title: 'x', state: 'resolved', topic: 'websites', openedAt: at(9, 23), resolvedAt: at(10, 1) }, facts = factsOf(night, noon);
  assert.deepEqual([days('2026-03-09', '2026-03-09'), days('2026-03-10', '2026-03-10'), days('2026-03-11', ''), days('', '2026-03-08'), days('2026-03-12', '2026-03-09')].map(w => fits(facts, w, noon)), [true, true, false, false, true]);
  assert.deepEqual((['today', 'week', 'month'] as const).map(period => fits(facts, wanted({ period }), noon)), [false, true, true]);
  assert.ok(fits(factsOf({ ...night, state: 'needsYou', resolvedAt: undefined }, noon), wanted({ period: 'today' }), noon), 'It is still open.');
  assert.deepEqual([wanted({}), wanted({ text: ' ' }), days('', ''), days('2026-03-09', ''), wanted({ type: 'disks' })].map(isOn), [false, false, false, true, true]);
});

test('only types that are there can be chosen, also from an older server', () => {
  const facts = [{ topic: 'websites' }, { topic: 'toString' }, { isAttack: true }, { isProblem: false }].map(m => factsOf({ id: '1', title: 'x', state: 'answered', ...m }, now));
  assert.deepEqual(facts.map(f => f.type), ['websites', 'other', 'attacks', 'questions']);
  assert.deepEqual(typesOf(topics, facts.slice(0, 1), 'disks').map(([id]) => id), ['websites', 'disks']);
});

test('older problems come after the latest, without those that were taken off the list', () => {
  const problem = (id: string, minutes: number, more = {}): Problem => ({ id, title: id, state: 'resolved', openedAt: ago(minutes), ...more });
  const past = [problem('gone', 5), problem('b', 10, { details: 'inside' }), problem('old', 90)];
  assert.deepEqual(withPast([problem('a', 1), problem('b', 10)], past).map(i => [i.id, i.details]), [['a', undefined], ['b', 'inside'], ['old', undefined]]);
  assert.deepEqual([withPast([], past), withPast([problem('a', 1)], null).length], [[], 1]);
});
