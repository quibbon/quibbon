'use strict';
// The real dashboard with invented servers behind it, for screenshots and for a look without installing anything:
//   node docs/demo/serve.js        then open http://127.0.0.1:5099
// Every name, address and number in here is made up. Nothing is measured and nothing is run. It needs only Node.js,
// and builds the dashboard first.
//
// The story: at night, the reports of a small shop leave transactions open until its database has no connection left, and the shop is down.
// Approve the fix, and it recovers. "Reset" is http://127.0.0.1:5099/demo/reset, and /demo/quiet has no problem at all.

const http = require('http'), fs = require('fs'), path = require('path'), { execSync } = require('child_process');
const root = path.join(__dirname, '../../src/Quibbon/wwwroot'), web = path.join(__dirname, '../../src/Quibbon.Web'), built = path.join(web, 'dist');
if (!fs.existsSync(path.join(web, 'node_modules'))) execSync('npm ci', { cwd: web, stdio: 'ignore' });
execSync('npm run build', { cwd: web, stdio: ['ignore', 'ignore', 'inherit'] });
// The same rules for the browser as from the real server, so that nothing works here that would not work there.
const rules = /ContentSecurityPolicy = "([^"]+)"/.exec(fs.readFileSync(path.join(root, '../Dashboard.cs'), 'utf8'))[1];
const port = Number(process.env.PORT || 5099);
const version = /<Version>([^<]+)/.exec(fs.readFileSync(path.join(__dirname, '../../Directory.Build.props'), 'utf8'))[1];
// DEMO_NOW sets the clock, so that pictures always show the same time.
const offset = process.env.DEMO_NOW ? Date.parse(process.env.DEMO_NOW) - Date.now() : 0;
const now = () => Date.now() + offset;
const ago = (minutes, from = now()) => new Date(from - minutes * 60000).toISOString();

const GB = 2 ** 30, MB = 2 ** 20;

/** quiet, found, investigating, waiting, running, verifying, resolved */
let stage = 'waiting', opened = now() - 3 * 60000, approvedAt = 0;
const isDown = () => ['found', 'investigating', 'waiting', 'running'].includes(stage);

// Always the same "random" numbers, so that two pictures of the same moment are the same.
function noise(seed) { let x = seed * 7919 % 2147483647; return () => (x = x * 48271 % 2147483647) / 2147483647; }
function wave(seed, length, base, swing) {
  const next = noise(seed);
  let drift = 0;
  return Array.from({ length }, (_, i) => { drift = drift * .8 + (next() - .5) * swing; return Math.max(1, base + Math.sin(i / 9 + seed) * swing * .35 + drift); });
}

const machines = [
  { name: 'local', machine: 'watchtower', os: 'Debian GNU/Linux 13 (trixie)', cpu: 4, memory: 38, disk: 27, free: 14 * GB, down: 9e3, up: 14e3, days: 41 },
  { name: 'shop', group: 'Miller', os: 'Ubuntu 24.04.3 LTS', cpu: 23, memory: 61, disk: 54, free: 71 * GB, down: 412e3, up: 2.9e6, days: 18 },
  { name: 'mail', group: 'Miller', os: 'Debian GNU/Linux 13 (trixie)', cpu: 7, memory: 44, disk: 63, free: 88 * GB, down: 61e3, up: 48e3, days: 63 },
  { name: 'media', os: 'Ubuntu 26.04 LTS', cpu: 36, memory: 57, disk: 81, free: 742 * GB, down: 1.2e6, up: 6.4e6, days: 9 },
  { name: 'staging', group: 'Miller', os: 'Ubuntu 24.04.3 LTS', cpu: 11, memory: 49, disk: 46, free: 39 * GB, down: 22e3, up: 31e3, days: 5 },
];

const trouble = () => ({
  id: 'demo-shop', ruleKey: 'website-down:shop.example.com', title: 'Website shop.example.com is down', topic: 'websites', openedAt: new Date(opened).toISOString(), isProblem: true, identifiedBy: ['found', 'investigating'].includes(stage) ? 'nobody' : 'ai', isSilent: false, canBeSilent: true,
  state: { found: 'queued', investigating: 'investigating', waiting: 'waitingForApproval', running: 'waitingForApproval', verifying: 'verifying', resolved: 'resolved' }[stage],
});

const at = seconds => new Date(opened + seconds * 1000).toISOString();
const queries = `  pid  | application   | state               | since
 21877 | shop-web      | active              | 00:00:01
 22140 | shop-reports  | idle in transaction | 00:47:12
 22141 | shop-reports  | idle in transaction | 00:46:58
 22143 | shop-reports  | idle in transaction | 00:46:31
 ... 84 more of shop-reports, idle in transaction`;

function investigation() {
  const entries = [
    { at: at(0), kind: 'problem', title: 'Website shop.example.com is down', text: 'https://shop.example.com/ answers with status 500.' },
    { at: at(0), kind: 'check', title: 'overview, when the problem was found', text: 'CPU 23%, memory 61%, disk / 54%\nnginx: running\nshop-web: running\nshop-db: running\nshop-reports: running\nshop.example.com: status 500' },
  ];
  const step = { found: 0, investigating: 2 }[stage] ?? 3;
  if (step > 0) entries.push({ at: at(9), kind: 'check', title: 'service(name=docker:shop-web), to find out: why the shop answers with an error', text: '02:10:41 ERROR connection to server at "shop-db", port 5432 failed: FATAL: sorry, too many clients already\n02:10:43 ERROR connection to server at "shop-db", port 5432 failed: FATAL: sorry, too many clients already' });
  if (step > 1) entries.push({ at: at(17), kind: 'check', title: 'shop-db.queries(), to find out: who holds the connections of the database', text: queries });
  if (step > 0) entries.splice(2, 0, { at: at(4), kind: 'check', title: 'recent_changes()', text: 'Changes of the last 7 days, the latest at the end:\n- 21 hours ago: 4 packages were updated, installed or removed: nginx, nginx-common, libssl3t64, openssl\n- 21 hours ago: Service nginx was started again\n- 54 minutes ago: File /srv/shop/compose.yaml was changed\n- 52 minutes ago: Container shop-reports was created again, from the image shop-reports:2.8 instead of shop-reports:2.7, with other values in its environment (REPORT_WORKERS)' });
  const diagnosis = step < 3 ? null : {
    summary: 'The shop is down because its database has no free connection. The container `shop-reports` holds 87 of the 100, and has done nothing with them for 47 minutes. Restarting it frees them.',
    cause: 'It began with version 2.8 of `shop-reports`, which was installed 52 minutes ago. Its report opens a transaction for each page and never closes it. At 02:10 the limit was reached, and `shop-web` could not connect any more.',
    severity: 'high',
    steps: [{ text: 'So that it does not come back, close the transactions in the report job, or let PostgreSQL end forgotten ones.', command: '' }],
  };
  if (diagnosis) entries.push({ at: at(26), kind: 'diagnosis', title: '', text: diagnosis.summary });
  const done = ['verifying', 'resolved'].includes(stage);
  const preview = 'Restart the container shop-reports, or start it if it is stopped.', result = 'shop-reports was restarted and is running.';
  if (done) entries.push({ at: new Date(approvedAt).toISOString(), kind: 'action', title: 'restart_service, approved by phone: done', text: `${preview}\n${result}` });
  if (stage === 'resolved') entries.push({ at: new Date(approvedAt + 22000).toISOString(), kind: 'note', title: '', text: 'The problem is gone.' });
  return {
    ...trouble(), entries, diagnosis,
    proposals: diagnosis ? [{ id: 'p1', action: 'restart_service', arguments: { service: 'docker:shop-reports' }, preview, estimate: '', reason: 'This frees the 87 connections at once. Only tonight\'s report has to run again.', state: done ? 'succeeded' : stage === 'running' ? 'running' : 'pending', result: done ? result : null, helped: stage === 'resolved' ? true : null }] : [],
    tokens: step === 0 ? null : { answers: step, input: [0, 2140, 5230, 9480][step], output: [0, 96, 188, 463][step], isEstimated: false },
  };
}

// What else can be opened.
const others = {
  'demo-reboot': () => ({ ...updates, openedAt: ago(60 * 30), proposals: [], tokens: null, diagnosis: { summary: 'The server runs an older kernel than the one that is installed. Restart it when nobody needs it.', cause: 'A new kernel came with the updates of yesterday. It is only used after a restart.', severity: 'low', steps: [{ text: 'Restart the server in the evening. The photos are away for about a minute.', command: 'sudo systemctl reboot' }] },
    entries: [{ at: ago(60 * 30), kind: 'problem', title: 'The server needs a reboot', text: 'Packages that ask for it: linux-image-7.0.0-18-generic' }] }),
  'demo-old': () => ({ id: 'demo-old', ruleKey: 'watch:updates', title: 'Security updates are not installed', state: 'resolved', isProblem: true, openedAt: ago(60 * 52), resolvedAt: ago(60 * 21), tokens: null, diagnosis: null,
    entries: [{ at: ago(60 * 52), kind: 'problem', title: 'Security updates are not installed', text: '4 security updates wait for more than a day.' }, { at: ago(60 * 21), kind: 'action', title: 'install_security_updates, approved by dashboard: done', text: 'nginx, nginx-common, libssl3t64 and openssl were updated.' }, { at: ago(60 * 21), kind: 'note', title: '', text: 'The problem is gone.' }],
    proposals: [{ id: 'p0', action: 'install_security_updates', preview: 'Install 4 security updates: nginx, nginx-common, libssl3t64, openssl.', estimate: '', reason: 'They close known holes.', state: 'succeeded', result: '4 packages were updated.', helped: true }] }),
  'demo-question': () => ({ id: 'demo-question', title: 'Is anything unusual on any server this week?', state: 'answered', openedAt: ago(60 * 9), ruleKey: null, proposals: [], tokens: { answers: 3, input: 8120, output: 311, isEstimated: false }, entries: [{ at: ago(60 * 9), kind: 'person', title: '', text: 'Is anything unusual on any server this week?' }],
    diagnosis: { summary: 'Two things stand out:\n\n- The disk of `media` grows by about 81 GB a day and is full in about 9 days.\n- `staging` was away for more than a day last week.\n\nThe other servers look as usual.', cause: '', severity: 'low', steps: [] } }),
};
const updates = { id: 'demo-reboot', ruleKey: 'watch:reboot', title: 'The server needs a reboot', topic: 'updates', openedAt: '', state: 'needsYou', identifiedBy: 'ai', isSilent: true, canBeSilent: true };
const problemsOf = name => name === 'shop' && stage !== 'quiet' && stage !== 'resolved' ? [trouble()] : name === 'media' ? [{ ...updates, openedAt: ago(60 * 30) }] : [];

/** The newest first. The oldest ones are only found with the filters, or with "Show older ones". */
const incidentsOf = name => name !== 'shop' ? problemsOf(name) : [...(stage === 'quiet' ? [] : [trouble()]),
  { id: 'demo-attack', title: 'Possible attack from 203.0.113.47: 212 failed logins over SSH', topic: 'attacks', isAttack: true, attacker: '203.0.113.47', state: 'resolved', openedAt: ago(60 * 28), resolvedAt: ago(60 * 27), isProblem: true, identifiedBy: 'rules', canIgnore: true },
  { id: 'demo-old', title: 'Security updates are not installed', topic: 'updates', state: 'resolved', openedAt: ago(60 * 52), resolvedAt: ago(60 * 21), isProblem: true, identifiedBy: 'ai', canBeSilent: false },
  { id: 'demo-network', title: 'Possible attack from 198.51.100.0/24: 9 addresses of one network try logins', topic: 'attacks', isAttack: true, state: 'resolved', openedAt: ago(60 * 24 * 12), resolvedAt: ago(60 * 24 * 11.9), isProblem: true, identifiedBy: 'rules', canIgnore: true }];

function card(m, i) {
  const problems = problemsOf(m.name);
  return {
    outside: m.name === 'shop' ? [{ name: 'shop.example.com', isUp: !isDown(), latencyMs: 143, note: '' }] : m.name === 'mail' ? [{ name: 'webmail.example.com', isUp: true, latencyMs: 96, note: '' }] : m.name === 'media' ? [{ name: 'photos.example.org', isUp: true, latencyMs: 211, note: '' }] : [],
    updateNotice: '', name: m.name, group: m.group ?? '', online: true, lastSeen: ago(0), managed: true, problem: '', version, tokens: tokens(m, i), identified: identified(m, i), machine: m.machine ?? m.name, system: 'Linux', dryRun: false,
    cpu: m.cpu, memory: m.memory, fullestDisk: m.disk, os: m.os, upSince: ago(m.days * 1440), diskFree: m.free, networkIn: m.down, networkOut: m.up, trend: wave(i + 3, 60, m.cpu, 14),
    problems, open: problems.length, waiting: problems.filter(p => !p.isSilent && ['waitingForApproval', 'needsYou'].includes(p.state)).length,
  };
}

const statusPages = {
  address: 'https://status.example.com',
  pages: [{ id: '4f0c2a9be1d7436f8a5530c1b7e2d964', title: 'Miller: shop and mail', note: 'On Sunday from 20:00 to 21:00 we work on the server.', sites: [{ server: 'shop', site: 'shop.example.com', label: 'Online shop' }, { server: 'mail', site: 'webmail.example.com', label: 'E-mail' }] }],
  choices: [{ server: 'shop', site: 'shop.example.com' }, { server: 'mail', site: 'webmail.example.com' }, { server: 'media', site: 'photos.example.org' }],
};

// The AI is only needed when something breaks, so most of the time nothing is used.
const identified = (m, i) => ({ lastHour: { rules: 1, ai: 0 }, today: { rules: 2 + i, ai: 0 }, week: { rules: 38 + 9 * i, ai: 2 }, month: { rules: 171 + 22 * i, ai: 7 + i }, total: { rules: 402 + 31 * i, ai: 19 + i }, since: ago(60 * 24 * 74) });
const tokens = (m, i) => {
  const use = (answers, input, output) => ({ answers, input, output, isEstimated: false }), tonight = m.name === 'shop' && !['quiet', 'found'].includes(stage) ? [3, 9480, 463] : [0, 0, 0];
  const plus = (answers, input, output) => use(tonight[0] + answers, tonight[1] + input, tonight[2] + output);
  return { lastHour: plus(0, 0, 0), today: plus(0, 0, 0), week: plus(9 + i, 41200 + 7300 * i, 2100 + 240 * i), month: plus(38 + 4 * i, 172000 + 31000 * i, 8900 + 900 * i), total: plus(96 + 11 * i, 431000 + 84000 * i, 22400 + 2300 * i), since: ago(60 * 24 * 74) };
};

// A cookie "demo-role" shows the dashboard as a viewer or an operator sees it, somebody of the client Miller with "client" (who may approve fixes with "demo-approver=yes"), or the page to sign in with "nobody".
const roleOf = request => /demo-role=(\w+)/.exec(request.headers.cookie ?? '')?.[1] ?? 'administrator';
const people = () => ({
  accounts: [
    { id: 'a1', name: 'anna', role: 'administrator', addedAt: ago(60 * 24 * 40), lastSignIn: ago(0), hasPassword: true, codeUntil: null, isMe: true }, { id: 'a2', name: 'ben', role: 'operator', addedAt: ago(60 * 24 * 40), lastSignIn: ago(60 * 6), hasPassword: true, codeUntil: null, isMe: false },
    { id: 'a3', name: 'clara', role: 'viewer', addedAt: ago(90), lastSignIn: null, hasPassword: false, codeUntil: ago(-60 * 70), isMe: false },
    { id: 'a4', name: 'erik', role: 'viewer', client: 'c1', addedAt: ago(60 * 24 * 3), lastSignIn: ago(60 * 5), hasPassword: false, passkeys: 2, codeUntil: null, isMe: false, email: 'erik@example.com', mailOn: true, browsers: 1, mayApprove: true },
    { id: 'a5', name: 'frida', role: 'viewer', client: 'c1', addedAt: ago(120), lastSignIn: null, hasPassword: false, passkeys: 0, codeUntil: ago(-60 * 70), isMe: false, email: 'frida@example.com', mailOn: false, browsers: 0 },
  ],
  clients: [{ id: 'c1', name: 'Miller', servers: ['shop', 'mail', 'staging'], mostServers: 5, monthlyAi: 4e6, lastDay: '2026-03-18', ai: { counted: 3412000, answers: 118, isEstimated: false, resetsOn: '2026-04-01', amount: 4e6, granted: 0, percent: 85 } }], entrance: 'https://care.example.com', hasAlerts: true, hasMail: true,
  phones: [{ name: 'ben-phone', hasOwner: true, owner: 'ben' }, { name: 'spare', hasOwner: false, owner: null }], telegram: { hasOwner: true, owner: 'anna' },
});
const code = { name: 'dora', role: 'operator', code: '00112233445566778899aabbccddeeff', until: ago(-60 * 72) };

const passkeys = () => [{ id: 'k1', name: 'Made on Windows PC', addedAt: ago(60 * 24 * 3), lastUsed: ago(60 * 5), isThis: true }, { id: 'k2', name: 'My phone', addedAt: ago(60 * 24 * 2), lastUsed: null, isThis: false }];
const question = { ticket: 'demo', options: JSON.stringify({ challenge: 'AAAA', rp: { name: 'Quibbon' }, user: { id: 'AAAA', name: 'erik', displayName: 'erik' }, pubKeyCredParams: [{ type: 'public-key', alg: -7 }] }) };
const deviceCode = { link: 'https://care.example.com/#device/00112233445566778899aabbccddeeff', size: 41, path: 'M4,4h7v7h-7z M12,4h1v2h-1z M14,4h2v1h-1v2h-2v-1h1z M20,4h1v1h-1z M22,4h4v2h-1v1h-1v-2h-2z M27,4h1v2h1v3h-1v-1h-1z M30,4h7v7h-7z M5,5v5h5v-5z M16,5h1v1h1v-1h1v1h1v2h-1v-1h-2v1h1v2h-1v-1h-1z M31,5v5h5v-5z M6,6h3v3h-3z M22,6h1v1h1v1h1v4h-1v2h-3v1h-1v-2h1v-1h-1v1h-2v-1h1v-1h1v-1h-1v-1h1v-1h1v-1h1z M32,6h3v3h-3z M12,7h1v1h-1z M25,7h1v1h-1z M22,8v2h-1v1h1v-1h1v1h1v-1h-1v-2z M15,9h1v1h-1z M12,10h1v2h-1z M14,10h1v1h-1z M16,10h1v1h-1z M18,10h1v1h-1z M26,10h1v1h1v1h-2z M28,10h1v1h-1z M15,11h1v1h-1z M4,12h1v1h1v1h-1v3h2v-1h-1v-1h1v-1h1v1h2v1h-2v1h1v2h-3v-1h-1v2h-1z M6,12h2v1h-2z M9,12h3v4h-1v-1h-1v-1h1v-1h-2z M14,12h1v1h-1z M25,12h1v1h-1z M30,12h1v1h1v1h1v-2h1v1h1v-1h2v1h-1v1h-2v4h-1v1h-1v-1h-1v4h1v-2h1v1h1v1h-1v2h2v2h-1v-1h-1v1h1v1h-2v-1h-1v-1h-1v1h-1v2h1v-2h1v1h1v1h1v1h1v1h-1v1h4v3h-2v-1h1v-1h-1v1h-1v-1h-1v1h-1v2h1v-1h2v1h-1v2h-2v-1h-1v-1h-1v-1h1v-1h-3v1h-1v-2h-2v-2h3v-3h-1v-1h-2v-1h1v-2h1v2h1v-1h4v-1h-4v-1h-4v-1h-2v-1h1v-1h-2v-1h2v-1h2v-1h1v2h-1v1h-1v1h1v-1h1v1h2v1h1v-1h-1v-1h-2v-1h3v1h1v-1h-1v-1h2v-1h-1v-1h-1v2h-1v-2h-1v-1h-1v-1h3v1h1z M8,13h1v1h-1z M13,13h1v1h-1z M15,13h3v2h-1v1h-1v-1h-1z M25,14h1v1h-1z M36,14h1v3h-1v1h-1v-2h1z M13,15h2v1h-2z M22,15h3v1h-2v1h-4v1h-1v1h-1v-1h-2v-1h3v-1h4z M32,15v1h1v-1z M10,16h1v1h-1z M11,17h1v4h2v1h-1v1h1v1h-1v1h2v-5h-2v-3h1v2h3v1h-1v1h1v-1h1v-1h2v1h-1v1h-1v1h-1v1h-1v1h1v1h-1v1h-1v2h-2v-1h-3v1h1v1h-2v-1h-1v-2h-1v1h-1v-3h1v-1h1v1h1v1h1v1h2v-1h-2v-1h1v-1h1v-1h-1v-1h-1v-1h1v-1h-1v-1h1z M33,19h2v1h-2z M5,20h1v1h-1z M8,20h1v3h-1z M4,21h1v1h-1z M19,21h1v2h-2v-1h1z M21,21h1v1h1v2h-1v2h1v2h1v3h-1v-2h-1v2h-1v-1h-2v1h-3v-2h1v1h1v-1h3v-1h1v-1h-1v-1h-1v2h-1v-1h-1v-1h1v-1h1v-2h1z M35,21h2v1h-2z M6,22h1v1h-1z M10,22h1v1h-1z M34,22h1v1h-1z M4,23h1v3h-1z M17,23h1v1h-1z M35,23h2v1h-2z M24,24h1v1h-1z M36,25h1v2h-2v-1h1z M16,26h1v1h1v2h-1v-1h-1z M5,27h1v1h-1z M4,28h1v1h-1z M6,28h1v1h-1z M15,28h1v1h-1z M26,28h1v1h-1z M34,28h1v1h-1z M12,29h2v1h1v1h-1v1h1v1h-1v1h-1v1h-1v-2h1v-1h-1z M29,29v3h3v-3z M4,30h7v7h-7z M30,30h1v1h-1z M5,31v5h5v-5z M15,31h1v1h-1z M6,32h3v3h-3z M16,32h2v1h1v1h1v1h-1v1h-1v-2h-1v-1h-1z M20,33h4v1h-2v1h2v-1h1v-1h1v1h1v1h1v1h1v1h-2v-1h-1v-1h-1v1h1v1h-3v-1h-1v1h-2v-1h1v-2h-1z M16,34h1v1h-1z M28,34h1v1h-1z M36,35h1v1h-1z M12,36h1v1h-1z M14,36h1v1h-1z M30,36h1v1h-1z' }, scans = {};

const ofMiller = ['shop', 'mail', 'staging'];
/** What happened with the client Miller. Its people see no names of the team. */
function clientLog(forTeam, isOlder) {
  const entry = (hour, by, what, more = {}) => ({ at: at(-hour * 3600), by, what, isTeam: false, server: '', detail: '', isForTeam: false, ...more }), team = { isTeam: true };
  const all = isOlder ? [entry(200, 'anna', 'added the server shop', { ...team, server: 'shop' }), entry(201, 'anna', 'added the client Miller', { ...team, isForTeam: true })] : [
    entry(2, 'erik', 'signed in with the passkey Laptop', { detail: 'from 203.0.113.7' }),
    entry(4, 'erik', 'approved an action: Restart the container shop-web, or start it if it is stopped. It worked.', { server: 'shop' }),
    entry(5, 'ben', 'approved an action: Restart the service nginx, or start it if it is stopped. It worked.', { ...team, server: 'shop' }),
    entry(30, 'anna', 'changed the limits', { ...team, isForTeam: true, detail: 'servers: 5 at most, AI in a month: 4,000,000 tokens, last day: 18 March 2026 (UTC)' }),
    entry(31, 'erik', 'switched alerts on, by e-mail', { detail: 'from 203.0.113.7' }),
    entry(52, 'erik', 'added the passkey Laptop', { detail: 'from 203.0.113.7' })];
  return { entries: all.filter(e => forTeam || !e.isForTeam).map(e => forTeam ? e : { ...e, by: e.isTeam ? '' : e.by, detail: '' }), older: isOlder ? null : 1200 };
}
const isApprover = cookies => /demo-approver=yes/.test(cookies ?? '');
const servers = (role, cookies = '') => role === 'client' ? { isHub: true, me: { name: 'erik', role: 'viewer', hasAccount: true, isClient: true, client: 'Miller', mayApprove: isApprover(cookies), ai: { percent: 85, resetsOn: '2026-04-01', isNone: false }, access: { lastDay: '2026-03-18', hasEnded: /demo-ended=yes/.test(cookies), ask: 'help@example.com' } }, phone: '', id: '', port: 0, waiting: 0, updates: null, version: machines.map(card)[0].version, servers: /demo-ended=yes/.test(cookies) ? [] : machines.map(card).filter(s => ofMiller.includes(s.name)).map(s => ({ ...s, group: '', tokens: null })) } : ({ isHub: true, me: { name: 'anna', role, hasAccount: true }, phone: '', id: 'demo', port: 0, waiting: 0, updates: null, servers: machines.map(card) });

const actions = [
  ['restart_service', 'Restarts a service or container, or starts it when it is stopped.', 'ask'], ['reload_service', 'Has a web server read its configuration and certificates again, without an interruption. The configuration is tested first.', 'auto'],
  ['clean_disk', 'Frees disk space by deleting old files from one of the cleanup targets. The files cannot be restored.', 'ask'], ['block_address', 'Blocks one public IP address that attacks or floods this server, for a limited time.', 'ask'], ['block_range', 'Blocks a range of up to 256 addresses for a limited time.', 'ask'],
  ['install_security_updates', 'Installs the security updates that wait, and no others. Services of the updated packages restart.', 'ask'], ['run_backup', 'Runs a backup now, and checks that it left new files.', 'ask'],
  ['update_container', 'Updates a container to the newest image of the same name and tag. Its settings and volumes stay. If the new one does not work, the old one comes back.', 'ask'],
].map(([name, description, mode]) => ({ name, description, mode, alwaysAsks: ['block_range', 'update_container'].includes(name), isFixed: false }));

const topics = [['services', 'Services, containers and failed jobs'], ['websites', 'Websites, certificates and web servers'], ['load', 'CPU, memory and other limits'], ['disks', 'Disks'], ['backups', 'Backups and jobs that report in'], ['updates', 'Updates and needed reboots'], ['applications', 'Databases and other applications'], ['security', 'New accounts, SSH keys and open ports'], ['attacks', 'Attacks']].map(([id, title]) => ({ id, title, isOn: true })).concat({ id: 'attacks-at-once', title: 'Each attack right away, not only in the summary at 8:00', isOn: false });

function state(name) {
  if (name === 'fleet') return { incidents: [{ id: 'demo-question', title: 'Is anything unusual on any server this week?', state: 'answered', topic: 'questions', isProblem: false, openedAt: ago(60 * 9), ruleKey: null }], llm: 'qwen3:14b' };
  const m = machines.find(x => x.name === name), i = machines.indexOf(m), n = 120, isShop = name === 'shop';
  if (!m) return null;
  const cpu = wave(i + 3, n, m.cpu, 14), memory = wave(i + 23, n, m.memory, 4), networkIn = wave(i + 43, n, m.down / 1000, m.down / 2500), networkOut = wave(i + 63, n, m.up / 1000, m.up / 2500);
  const services = isShop ? ['nginx', 'docker:shop-web', 'docker:shop-db', 'docker:shop-reports'] : name === 'mail' ? ['postfix', 'dovecot', 'nginx'] : name === 'media' ? ['docker:photos', 'nginx'] : ['nginx'];
  const valid = days => new Date(now() + days * 864e5).toISOString().slice(0, 10);
  const used = isDown() ? 100 : 14;
  return {
    llm: 'qwen3:14b', aiProblem: '', readable: { logs: isShop ? ['nginx-access', 'nginx-error'] : ['nginx-error'], services: services.map(s => s.replace('docker:', '')) }, hasTimeline: true, hasTrends: true, dryRun: false, timeZone: 'Europe/Berlin', helperProblem: '', isBlockingBroken: false, blockingProblem: '', blocksByItself: isShop, rulesFirst: true, websiteRules: true, updateNotice: '',
    now: {
      machine: { cpuPercent: cpu.at(-1), memoryPercent: memory.at(-1), memoryAvailableBytes: 16 * GB * (1 - memory.at(-1) / 100), memoryTotalBytes: 16 * GB, disks: [{ name: '/', usedPercent: m.disk, freeBytes: m.free, totalBytes: m.free / (1 - m.disk / 100) }] },
      forecasts: name === 'media' ? [{ name: '/', days: 9.2, bytesPerDay: m.free / 9.2 }] : [],
      services: services.map(s => ({ name: s, state: 'running' })), websites: isShop ? [{ name: 'shop.example.com', up: !isDown(), latencyMs: 118 }] : [],
      watches: isShop ? [
        { id: 'kit:shop-db', findings: [], lines: [`shop-db: Connections in use: ${used}%`, 'shop-db: Queries that wait for a lock: 0'], problem: '' },
        { id: 'certificate:shop.example.com', findings: [], lines: [`Certificate of shop.example.com: valid until ${valid(61)}, 61 days left`], problem: '' },
        { id: 'backup:shop', findings: [], lines: ['Backup shop, shop-*.dump: 23.2 hours old, 1.8 GB'], problem: '' },
        { id: 'restore:shop', findings: [], lines: ['Restore of shop: worked 2 days ago, 41 tables with 1,204,318 rows'], problem: '' },
        { id: 'images', findings: [], lines: ['Container images: 3 are the newest'], problem: '' },
        { id: 'hardening', findings: [], lines: ['Hardening test: nothing important, 1 tip'], problem: '', hardening: { at: ago(60 * 22.7), checked: ['SSH', 'firewall', 'open ports', 'accounts', 'file permissions', 'updates', 'containers'], notChecked: [], items: [
          { name: 'container-proxy', area: 'containers', level: 'important', title: 'The container proxy has rights over the whole server', why: 'The reason: it can control Docker.', steps: [], isAccepted: true },
          { name: 'updates-by-hand', area: 'updates', level: 'tip', title: 'Security updates do not install by themselves', why: 'Quibbon tells you when one waits for some days, and can install it when you approve. Without that, it waits until somebody has time.', isAccepted: false,
            steps: [{ text: 'Install the program that does it.', command: 'sudo apt install unattended-upgrades' }, { text: 'Switch it on.', command: 'sudo dpkg-reconfigure -plow unattended-upgrades' }] },
        ] } },
      ] : [],
    },
    history: cpu.map((c, k) => ({ at: ago((n - 1 - k) / 2), cpu: c, memory: memory[k], networkIn: networkIn[k] * 1000, networkOut: networkOut[k] * 1000 })),
    incidents: incidentsOf(name), hasAllIncidents: true,
    automations: [
      { name: 'Nightly security review', kind: 'security', schedule: 'every day at 03:00', next: new Date(now() + 45 * 60000).toISOString(), days: [], isPaused: false, isOwn: false, last: { id: 'demo-old', openedAt: ago(60 * 23), isQuiet: true, state: 'answered' } },
      { name: 'Morning look at the orders', kind: '', task: 'Look for errors in the log of the shop since yesterday, and tell me which are new.', schedule: 'every day at 07:00', at: '07:00', next: new Date(now() + 285 * 60000).toISOString(), days: [], isPaused: false, isOwn: true, reports: true, last: { id: 'demo-old', openedAt: ago(60 * 19), isQuiet: true, state: 'answered' } },
    ],
    alerts: { alertsItself: true, topics, problems: [] }, blocks: isShop ? [{ address: '203.0.113.47', until: new Date(now() + 20 * 36e5).toISOString() }] : [], changes: isShop ? [{ id: 'demo-update', title: 'Container shop-web has a newer image of ghcr.io/example/shop-web:2', at: ago(60 * 70) }] : [], actions, choices: actions,
    memory: { isForAi: true, total: 1, notes: isShop ? [{ id: 'n1', text: 'The shop is slow every Monday morning because of the newsletter. That is normal.', title: '', by: 'dashboard', at: ago(60 * 200) }] : [], lessons: isShop ? [{ key: 'l1', title: 'Disk / is almost full', times: 3, lastAt: ago(60 * 400), unaided: 0, fixes: [{ helped: 3, failed: 0, preview: 'Permanently delete files: old-logs = /var/log/*.gz and subdirectories, older than 14 days.' }] }] : [] },
    watched: {
      mayChange: true, logs: isShop ? ['nginx-access', 'nginx-error'] : ['nginx-error'], attacks: { isOn: true, logs: isShop ? ['nginx-access'] : [], problem: '' }, services: services.map(s => ({ name: s, isAdded: s === 'docker:shop-reports' })), websites: isShop ? [{ name: 'shop.example.com', url: 'https://shop.example.com/', isAdded: false }] : [], off: [], new: [],
      disks: [{ name: '/', isOn: true, used: m.disk, free: m.free, percent: 90, usual: 90, limit: 'at most 90%', isChosen: false }], kits: isShop ? [{ name: 'shop-db', title: 'PostgreSQL', isAdded: true, canRestore: true }] : [],
      certificates: isShop ? [{ name: 'shop.example.com', isAdded: false }] : [], backups: isShop ? [{ name: 'shop', path: '/var/backups/shop', isAdded: true, hasTest: true }] : [],
      jobs: isShop ? [{ id: 'j1', name: 'Nightly import of prices', everyMinutes: 1440, lateMinutes: 60, lastAt: ago(74), lastCode: '0', isLate: false, hasFailed: false }] : [],
    },
  };
}

// One value for each hour of the last 30 days. By day there is more to do than at night.
const trends = name => {
  const m = machines.find(x => x.name === name), i = machines.indexOf(m), n = 30 * 24, total = m.free / (1 - m.disk / 100), first = Math.floor(now() / 36e5) - n + 1;
  const [cpu, memory, load] = [wave(i + 103, n, m.cpu, 8), wave(i + 123, n, m.memory, 3), wave(i + 143, n, 1, .3)];
  return cpu.map((c, k) => {
    const hour = (first + k) % 24, busy = .55 + .45 * Math.sin((hour - 8) / 24 * 2 * Math.PI), left = n - 1 - k, isAway = name === 'staging' && left > 200 && left < 230;
    const used = name === 'media' ? total - m.free - left / 24 * m.free / 9.2 * (left < 240 ? 1 : .4) - (left < 240 ? 0 : 10 * m.free / 9.2 * .6) : total - m.free - left * total * .00004 + (k % 168) * total * .0002;
    return isAway ? null : {
      at: new Date((first + k) * 36e5).toISOString(), cpu: Math.min(100, c * busy * 1.4), highestCpu: Math.min(100, c * busy * 1.4 + 30), memory: Math.min(100, memory[k]), networkIn: m.down * busy * load[k], networkOut: m.up * busy * load[k],
      disks: { '/': { usedBytes: Math.max(0, used), totalBytes: total } }, websites: { shop: { 'shop.example.com': { checks: 240, up: k === 260 ? 188 : 240, ms: 110 + 20 * load[k] } }, mail: { 'webmail.example.com': { checks: 240, up: 240, ms: 90 + 10 * load[k] } }, media: { 'photos.example.org': { checks: 240, up: k > 410 && k < 414 ? 90 : 240, ms: 200 + 20 * load[k] } } }[name] ?? {},
    };
  }).filter(Boolean);
};

const lastWeek = () => {
  const line = (kind, text) => ({ kind, text }), entry = (name, lines) => ({ name, lines, problem: '', isFine: lines.every(l => l.kind === 'change') });
  return [
    entry('watchtower', [line('change', '6 packages updated or installed')]),
    entry('shop', [...(isDown() ? [line('needsYou', 'Needs you: Website shop.example.com is down')] : []), line('problem', `2 problems, ${isDown() ? 1 : 'all'} solved: Website shop.example.com is down; Security updates are not installed`), line('fix', '1 action by Quibbon: Install 4 security updates'),
      line('website', 'shop.example.com was up 99.87% of the time'), line('change', '4 packages updated or installed')]),
    entry('mail', []),
    entry('media', [line('disk', 'Disk /: full in about 9 days, because it grows by about 81 GB a day'), line('change', '3 packages updated or installed')]),
    entry('staging', [line('change', 'Restarted once')]),
  ];
};

const timeline = name => {
  const change = (minutes, kind, title, items = [], times = 1, since = minutes) => ({ at: ago(since), lastAt: ago(minutes), kind, title, items, total: items.length, times });
  if (name !== 'shop') return [change(60 * 30, 'update', '3 packages were updated, installed or removed', ['openssl 3.0.13-0ubuntu3.5 → 3.0.13-0ubuntu3.6', 'libssl3t64 3.0.13-0ubuntu3.5 → 3.0.13-0ubuntu3.6', 'curl 8.5.0-2ubuntu10.5 → 8.5.0-2ubuntu10.6']), change(60 * 24 * 9, 'start', 'The server started')];
  return [
    ...(stage === 'resolved' ? [{ ...change(0, 'action', 'Quibbon did: Restart the container shop-reports, or start it if it is stopped.', ['approved by phone']), at: new Date(approvedAt).toISOString(), lastAt: new Date(approvedAt).toISOString() }] : []),
    change(52, 'container', 'Container shop-reports was created again, from the image shop-reports:2.8 instead of shop-reports:2.7, with other values in its environment (REPORT_WORKERS)'),
    change(54, 'settings', 'File /srv/shop/compose.yaml was changed'),
    change(60 * 21, 'service', 'Service nginx was started again'),
    change(60 * 21 + 1, 'update', '4 packages were updated, installed or removed', ['nginx 1.24.0-2ubuntu7.4 → 1.24.0-2ubuntu7.5', 'nginx-common 1.24.0-2ubuntu7.4 → 1.24.0-2ubuntu7.5', 'libssl3t64 3.0.13-0ubuntu3.5 → 3.0.13-0ubuntu3.6', 'openssl 3.0.13-0ubuntu3.5 → 3.0.13-0ubuntu3.6']),
    change(60 * 24 * 3, 'service', 'Service cron was started again'), change(60 * 24 * 18, 'start', 'The server started'),
  ];
};

/** Somebody of a client who may approve this reads what it does. */
const forReader = (incident, request) => roleOf(request) !== 'client' ? incident
  : !isApprover(request.headers.cookie) ? { ...incident, tokens: null, proposals: incident.proposals.map(p => p.state === 'pending' ? { ...p, whyNot: 'Your account may only look. The people who look after your servers decide on this, or let you do it.' } : p) }
  : { ...incident, tokens: null, proposals: incident.proposals.map(p => p.state === 'pending' ? { ...p, effect: 'It is away for a moment while it starts again. Whoever uses it right then is interrupted.' } : p) };

const setStage = to => {
  if (to === 'found') opened = now();
  if (to === 'running') approvedAt = now();
  stage = to;
};
const later = (seconds, to, from) => setTimeout(() => { if (stage === from) setStage(to); }, seconds * 1000).unref();

const types = { '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.svg': 'image/svg+xml', '.woff2': 'font/woff2' };
const page = where => {
  const html = fs.readFileSync(path.join(root, 'index.html'), 'utf8').replaceAll('{product}', 'Quibbon').replaceAll('{source}', 'https://github.com/quibbon/quibbon');
  return where ? html.replace('<body>', `<body class="${where}">`).replace('<script type="module"', '<script src="/demo/phone.js"></script><script type="module"') : html;
};

http.createServer((request, response) => {
  const send = (status, body, type = 'application/json; charset=utf-8') => { response.writeHead(status, { 'Content-Type': type, 'Cache-Control': 'no-store', 'Content-Security-Policy': rules }); response.end(typeof body === 'string' || Buffer.isBuffer(body) ? body : JSON.stringify(body)); };
  const url = new URL(request.url, 'http://demo').pathname, parts = url.split('/').map(decodeURIComponent);
  request.resume();
  if (['/', '/phone', '/clients'].includes(url)) return send(200, page({ '/phone': 'phone', '/clients': 'client' }[url]), 'text/html; charset=utf-8');
  // There is no passkey here, so this signs for one.
  if (url === '/demo/phone.js') return send(200, "navigator.credentials.get = navigator.credentials.create = async () => ({ toJSON: () => ({}) });\n", types['.js']);
  if (parts[1] === 'demo') {
    if (parts[2] === 'reset') { opened = now() - 3 * 60000; stage = 'waiting'; } else if (['quiet', 'found', 'investigating', 'waiting', 'running', 'verifying', 'resolved'].includes(parts[2])) setStage(parts[2]); else return send(404, {});
    return send(200, { stage });
  }
  if (url === '/guide') return send(200, fs.readFileSync(path.join(built, 'guide.html'), 'utf8').replaceAll('{product}', 'Quibbon'), 'text/html; charset=utf-8');
  if (['/icon.svg', '/worker.js'].includes(url)) return send(200, fs.readFileSync(path.join(root, url)), types[path.extname(url)]);
  if (['/app.css', '/app.js', '/inter-latin-wght-normal.woff2'].includes(url)) return send(200, fs.readFileSync(path.join(built, url)), types[path.extname(url)]);
  if (url === '/api/push' && request.method === 'GET') return send(200, { publicKey: '', on: false });
  if (url === '/api/invited') return send(200, code);
  if (url === '/api/client/invited') return send(200, { name: 'erik', ...question });
  if (url === '/api/client/device') return send(200, { name: 'erik', client: 'Miller', ...question });
  if (url === '/api/client/ask') return send(200, question);
  if (['/api/client/join', '/api/client/device/join', '/api/client/sign-in'].includes(url)) { response.setHeader('Set-Cookie', 'demo-role=client; Path=/; SameSite=Strict'); return send(200, {}); }
  if (url.startsWith('/api/') && roleOf(request) === 'nobody') return send(401, {});
  if (url === '/api/accounts') return roleOf(request) === 'administrator' ? send(200, request.method === 'GET' ? people() : code) : send(403, { message: 'Only an administrator may do this.' });
  if (parts[2] === 'accounts' && parts[4] === 'code' && roleOf(request) === 'administrator') return send(200, { ...code, name: people().accounts.find(a => a.id === parts[3])?.name });
  if (url === '/api/me/alerts') return send(200, { hasMail: true, email: 'erik@example.com', mailOn: /demo-mail=on/.test(request.headers.cookie ?? ''), browsers: 1, publicKey: '' });
  if (url === '/api/me/alerts/browser/is') return send(200, { on: false });
  if (url === '/api/me/alerts/mail') { response.setHeader('Set-Cookie', `demo-mail=${/demo-mail=on/.test(request.headers.cookie ?? '') ? 'off' : 'on'}; Path=/; SameSite=Strict`); return send(200, {}); }
  if (url === '/api/me/alerts/test') return send(200, {});
  if (parts[2] === 'accounts' && ['email', 'approve'].includes(parts[4]) && roleOf(request) === 'administrator') return send(200, {});
  if (url === '/api/me/log' || (parts[2] === 'clients' && parts[4] === 'log' && roleOf(request) === 'administrator')) return send(200, clientLog(url !== '/api/me/log', new URL(request.url, 'http://demo').searchParams.has('before')));
  if (parts[2] === 'clients' && parts[4] === 'limits' && roleOf(request) === 'administrator') return send(200, { warning: '' });
  if (url === '/api/me/ai-key/ask') return send(200, question);
  if (['/api/me/ai-key', '/api/me/ai-key/remove'].includes(url) || (parts[2] === 'clients' && parts[4] === 'ai-key' && roleOf(request) === 'administrator')) return send(200, {});
  if (url === '/api/me/passkeys') return send(200, passkeys());
  if (['/api/me/passkeys/ask', '/api/me/passkeys/confirm'].includes(url)) return send(200, question);
  if (url === '/api/me/passkeys/add' || (parts[3] === 'passkeys' && parts[5] === 'remove')) return send(200, {});
  // The picture is a real QR code, of a link that opens nothing. Somebody scans it a few seconds later.
  if (url === '/api/me/passkeys/device') { const id = `d${Object.keys(scans).length}`; scans[id] = 0; return send(200, { id, until: ago(-10), ...deviceCode }); }
  if (parts[3] === 'passkeys' && parts[4] === 'device') return send(200, parts[6] === 'end' ? {} : { isOpen: true, added: ++scans[parts[5]] > 2 ? { id: 'k3', name: 'Made on iPhone' } : null });
  // Quibbon answers a client in the same way for a server of somebody else and for one that does not exist.
  if (roleOf(request) === 'client' && ((parts[2] === 'servers' && parts[3] && !ofMiller.includes(parts[3])) || ['/api/status', '/api/week', '/api/week/plan'].includes(url))) return send(404, {});
  if (url === '/api/servers') return send(200, servers(roleOf(request), request.headers.cookie));
  if (url === '/api/week/plan' && request.method === 'GET') return send(200, { isOn: true, day: 'monday', at: '08:00' });
  if (url === '/api/status' && request.method === 'GET') return send(200, statusPages);
  if (url === '/api/week' && request.method === 'GET') return send(200, lastWeek());
  if (parts[2] === 'servers' && request.method === 'GET') {
    if (parts[4] === 'state') return state(parts[3]) ? send(200, state(parts[3])) : send(404, {});
    if (parts[4] === 'trends') return send(200, trends(parts[3]));
    if (parts[4] === 'timeline') return send(200, timeline(parts[3]));
    if (parts[4] === 'incidents' && !parts[5] && request.method === 'GET') return send(200, incidentsOf(parts[3]));
    if (parts[4] === 'incidents') return parts[5] === 'demo-shop' && stage !== 'quiet' ? send(200, forReader(investigation(), request)) : others[parts[5]] ? send(200, others[parts[5]]()) : send(404, {});
  }
  if (parts[2] === 'servers' && parts[6] === 'proposals' && request.method === 'POST') {
    if (roleOf(request) === 'client' && !isApprover(request.headers.cookie)) return send(403, { message: 'The people who look after your servers decide this.' });
    if (parts[8] === 'confirm') return send(200, { ticket: 'demo', options: '{"challenge":"AAAA"}' });
    if (stage !== 'waiting') return send(409, {});
    if (parts[8] !== 'approve') return send(409, { message: 'Only approving is part of the demo.' });
    setStage('running');
    if (!process.env.DEMO_MANUAL) { later(2, 'verifying', 'running'); setTimeout(() => later(0, 'resolved', 'verifying'), 6000).unref(); }
    return send(200, { succeeded: true, message: 'shop-reports was restarted and is running.' });
  }
  if (request.method === 'POST') return send(409, { message: 'This is a demo with invented servers. Only the fix for the shop can be approved.' });
  send(404, {});
}).listen(port, '127.0.0.1', () => console.log(`Quibbon demo with invented servers: http://127.0.0.1:${port}  (as on a phone: /phone, as for clients: /clients)`));
