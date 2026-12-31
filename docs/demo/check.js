'use strict';
// Opens every page and every dialog of the dashboard in the demo, wide and narrow, light and dark. It fails when a script fails, when the rules for
// the browser stop something, or when something is wider than the screen. It needs Playwright (npm install -g playwright).
//   node docs/demo/check.js [folder for pictures]
const path = require('path'), fs = require('fs'), { spawn, execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const port = 5097, base = `http://127.0.0.1:${port}`, night = '2026-03-12T01:13:20Z', out = process.argv[2];

const pages = ['fleet', 'fleet/problems', 'fleet/pages', 'fleet/week', 'fleet/people', 'fleet/overview/fleet/demo-question', 'local', 'media', 'media/problems/media/demo-reboot', 'shop/problems/shop/demo-old',
  ...['overview', 'problems', 'changes', 'tasks', 'watched', 'messages', 'safety', 'problems/shop/demo-shop'].map(t => `shop/${t}`)];
const onPhone = ['fleet', 'fleet/problems', 'fleet/settings', 'shop', 'shop/problems', 'shop/changes', 'shop/tasks', 'shop/watched', 'shop/messages', 'shop/safety', 'shop/problems/shop/demo-shop', 'media/problems/media/demo-reboot'];
const button = (page, name) => page.getByRole('button', { name, exact: true }).first();
const choose = async (page, menu, item) => { await button(page, menu).click(); await page.getByRole('menuitem', { name: item, exact: true }).click(); };
/** What opens each dialog, and its title. */
const dialogs = [
  ['fleet', 'Change groups', 'Groups of servers'], ['fleet', 'Look for updates', 'Install security updates'], ['fleet/pages', 'Add a page', 'Add a status page'], ['fleet/pages', 'Change', 'Change the status page'],
  ['shop/problems', 'Add a note', 'Add a note for the AI'], ['shop/problems', 'Manage', 'What Quibbon remembers'], ['shop/problems', 'Forget', 'Delete this note?'], ['shop/tasks', 'New task', 'New scheduled task'],
  ['shop/tasks', p => choose(p, 'More for Morning look at the orders', 'Change'), 'Change the task'], ['shop/watched', 'Add by name', 'Watch something else'], ['shop/watched', 'Expect a job', 'Expect a job'],
  ['shop/watched', p => choose(p, 'More for Nightly import of prices', 'Change'), 'Change the job'], ['shop/watched', p => choose(p, 'More for /', 'Limit'), 'Limit of the disk /'], ['shop/watched', 'Switch off', 'Stop looking for attacks?'],
  ['shop/safety', p => p.getByLabel('What clean_disk may do').selectOption('auto'), 'Let clean_disk run without asking you?'], ['shop/safety', 'Remove from the hub', 'Remove shop from the hub?'], ['shop/problems/shop/demo-shop', p => choose(p, 'More', 'Add a note for the AI'), 'Add a note for the AI'],
  ['shop', async p => { await p.keyboard.press('Control+k'); await p.keyboard.type('why is it slow'); }, 'Ask the AI, or jump to a server'], ['fleet', p => p.locator('.side').getByRole('button', { name: 'Add a server' }).click(), 'Add a server'],
  ['fleet/people', 'Add a person', 'Add a person'], ['fleet/people', 'Change password', 'Change your password'], ['fleet/people', 'Add a client', 'Add a client'], ['fleet/people', p => p.locator('.card', { hasText: 'Miller' }).filter({ hasText: 'Add a client' }).getByRole('button', { name: 'Change', exact: true }).click(), 'Change Miller'], ['fleet/people', p => choose(p, 'More for Miller', 'Limits'), 'Limits of Miller'], ['fleet/people', p => choose(p, 'More for Miller', 'Set an own AI key'), 'Set an own AI key'], ['fleet/people', p => choose(p, 'More for ben', 'Remove'), 'Remove ben?'],
  ['fleet/people', async p => { await button(p, 'Add a person').click(); await p.getByLabel('Name').fill('dora'); await button(p, 'Add').click(); }, 'A code for dora'],
  ['fleet/people', p => choose(p, 'More for frida', 'New code'), 'A link for frida'], ['fleet/people', p => choose(p, 'More for erik', 'Lost passkey'), 'A new code for erik?'],
  ['fleet/people', p => choose(p, 'More for Miller', 'What happened'), 'What happened with Miller'],
  ['fleet/people', p => choose(p, 'More for frida', 'Send a link by e-mail'), 'Send frida a new link?'],
  ['fleet/people', p => choose(p, 'More for frida', 'E-mail for alerts'), 'E-mail for frida'],
  ['fleet/people', 'Let them approve', 'Let frida approve fixes?'],
  ['fleet/people', async p => { await button(p, 'Add a person').click(); await p.getByLabel('Belongs to').selectOption('c1'); await p.getByLabel('E-mail address').fill('dora@example.com'); await p.getByLabel('Let them approve fixes').check(); await p.getByLabel('Send the link to sign in').check(); }, 'Add a person'],
];
/** What a role must not be offered, on any page. The server refuses it too, which the unit tests check. */
const forAdministrators = ['Add a server', 'Change groups', 'Look for updates', 'Add a page', 'Add a person', 'New task', 'Look for more', 'Add by name', 'Expect a job', 'Choose logs', 'Manage', 'Forget', 'Remove from the hub'];
const notFor = { operator: forAdministrators, viewer: [...forAdministrators, 'Approve and run', 'Decline', 'Send', 'Add a note', 'Run now', 'Unblock', 'Undo', 'Send it now', 'More for this problem'] };
notFor.client = [...notFor.viewer, 'Add a client', 'Approve'];
const ofClient = ['fleet', 'fleet/problems', 'fleet/people', 'shop', 'shop/problems', 'shop/problems/shop/demo-shop', 'shop/changes', 'shop/tasks', 'shop/watched', 'shop/messages', 'shop/safety', 'mail'];

/** What is wider than the screen. */
const tooWide = page => page.evaluate(() => {
  const width = document.documentElement.clientWidth, isInside = e => { for (let p = e.parentElement; p; p = p.parentElement) if (/auto|scroll|hidden/.test(getComputedStyle(p).overflowX)) return true; return false; };
  return [document.documentElement.scrollWidth > width ? `the page is ${document.documentElement.scrollWidth} wide` : null,
    ...[...document.querySelectorAll('body *')].filter(e => { const b = e.getBoundingClientRect(); return b.width > 1 && getComputedStyle(e).visibility !== 'hidden' && b.right > width + 1 && !isInside(e); }).map(e => `${e.tagName} "${e.textContent.trim().slice(0, 40)}" goes out of the screen`)].filter(Boolean).slice(0, 3);
});

/** The address for clients: the link, the passkeys, and signing in again. */
async function checkEntrance(browser, wrong, onceAlone) {
  await Promise.all([['wide', { width: 1440, height: 900 }], ['narrow', { width: 390, height: 844 }]].flatMap(([kind, viewport]) => ['light', 'dark'].map(async colorScheme => {
    const context = await browser.newContext({ locale: 'en-GB', timezoneId: 'Europe/Berlin', viewport, colorScheme }), page = await context.newPage(), say = text => wrong.push(`clients ${kind} ${colorScheme}: ${text}`);
    page.setDefaultTimeout(8000);
    page.on('pageerror', e => say(e.message));
    page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) say(m.text()); });
    const look = async name => { (await tooWide(page)).forEach(say); if (out) await page.screenshot({ path: path.join(out, `clients-${kind}-${colorScheme}-${name}.png`) }); };
    try {
      await page.clock.install({ time: new Date(night) });
      await context.addCookies([{ name: 'demo-role', value: 'nobody', url: base }]);
      await page.goto(`${base}/clients`);
      await button(page, 'Sign in with your passkey').waitFor();
      for (const text of ['token', 'password']) if (await page.getByText(text).count() > 0) say(`"${text}" is on the page to sign in`);
      await look('sign-in');
      const [guide] = await Promise.all([context.waitForEvent('page'), page.getByRole('link', { name: 'How to use this page' }).click()]);
      await guide.getByRole('heading', { name: 'Add your phone or another device' }).waitFor();
      (await tooWide(guide)).forEach(t => say(`guide: ${t}`));
      if (out) await guide.screenshot({ path: path.join(out, `clients-${kind}-${colorScheme}-guide.png`), fullPage: true });
      await guide.close();
      // In the same tab, as when somebody clicks the link after the page.
      await page.evaluate(() => { location.hash = '#join/00112233445566778899aabbccddeeff'; });
      await page.getByText('Hello erik').waitFor();
      if (page.url().includes('join')) say('the code stays in the address');
      await page.getByText('A password manager may offer to keep the passkey').waitFor();
      await look('link');
      // The same page with the code of another device says whose account it is.
      await page.evaluate(() => { location.hash = '#device/00112233445566778899aabbccddeeff'; });
      await page.getByText('This adds this device to your account for Miller.').waitFor();
      if (page.url().includes('device')) say('the code of a device stays in the address');
      await look('device-link');
      await page.evaluate(() => { location.hash = '#join/00112233445566778899aabbccddeeff'; });
      await page.getByText('This adds this device').waitFor({ state: 'detached' });
      await page.getByLabel('Name of the passkey').fill('Laptop');
      await page.evaluate(() => history.replaceState(null, '', '/clients'));
      await button(page, 'Create a passkey').click();
      await page.locator('.page > *').first().waitFor();
      await look('servers');
      await page.goto('about:blank');
      await page.goto(`${base}/clients#fleet/people`);
      await page.getByText('Used here').waitFor();
      if (await page.getByRole('button', { name: 'Change password' }).count() > 0) say('a password is offered');
      await page.getByText('Whoever looks after your servers approved an action').waitFor();
      for (const text of ['ben', 'tokens', '203.0.113.7']) if (await page.getByText(text).count() > 0) say(`"${text}" of the team is in the log`);
      await button(page, 'Show older ones').click();
      await page.getByText('added the server shop').waitFor();
      await look('account');
      await button(page, 'Switch e-mails on').click();
      await page.getByText('E-mails go to erik@example.com.').waitFor();
      await button(page, 'Send a test').click();
      await page.getByText('Sent. It arrives in a moment.').waitFor();
      if (await page.getByText('need you').count() > 0) say('somebody of a client is asked to act');
      await look('alerts');
      await button(page, 'Use your own AI key').click();
      await page.getByLabel('API key of Anthropic').fill('sk-ant-api03-invented');
      await look('ai-key');
      await button(page, 'Confirm and test').click();
      await page.getByText('The key works and is in use now.').waitFor();
      await button(page, 'Add another device').click();
      await look('device');
      await button(page, 'Confirm').click();
      await page.getByRole('img', { name: 'QR code with the link below' }).waitFor();
      await look('device-code');
      await page.getByText('Another device is signed in now, with the new passkey Made on iPhone.').waitFor();
      await look('device-added');
      await button(page, 'Remove this device').click();
      await page.getByText('The device is removed and signed out.').waitFor();
      // Closing it ends the code.
      await button(page, 'Add another device').click();
      await button(page, 'Confirm').click();
      await page.getByRole('img', { name: 'QR code with the link below' }).waitFor();
      await Promise.all([page.waitForRequest(r => /\/device\/[^/]+\/end$/.test(r.url())), page.locator('dialog footer').getByRole('button', { name: 'Close' }).click()]);
      await button(page, 'Add a passkey').click();
      await page.getByLabel('Name', { exact: true }).fill('My tablet');
      await look('add');
      await button(page, 'Confirm').click();
      await button(page, 'Create the passkey').waitFor();
      await page.getByText('A password manager may offer to keep the passkey').waitFor();
      await look('add-confirmed');
      await Promise.all([page.waitForResponse(r => r.url().endsWith('/api/me/passkeys')), button(page, 'Create the passkey').click()]);
      await page.locator('dialog[open]').waitFor({ state: 'detached' });
      await page.getByText('The passkey is added.').waitFor();
      await button(page, 'Remove').click();
      await page.getByRole('alertdialog', { name: 'Remove Made on Windows PC?' }).waitFor();
      await look('remove');
      // Without the right, the team decides. With it, everything can be read before the passkey is asked for.
      const fix = `${base}/clients#shop/problems/shop/demo-shop`;
      await page.goto('about:blank');
      await page.goto(fix);
      await page.getByText('Your account may only look. The people who look after your servers decide on this, or let you do it.').waitFor();
      for (const name of ['Approve', 'Decline']) if (await page.getByRole('button', { name, exact: true }).count() > 0) say(`"${name}" is offered without the right`);
      await context.addCookies([{ name: 'demo-approver', value: 'yes', url: base }]);
      await page.goto('about:blank');
      await page.goto(`${base}/clients#fleet`);
      await button(page, 'Approve').waitFor();
      await look('fix-waits');
      await page.goto('about:blank');
      await page.goto(fix);
      await button(page, 'Approve').waitFor();
      await look('fix');
      for (const [name, title] of [['Decline', 'Decline this fix?'], ['Approve', 'Approve this fix?']]) {
        await button(page, name).click();
        const dialog = page.getByRole('dialog', { name: title });
        for (const text of ['Restart the container shop-reports, or start it if it is stopped.', 'This frees the 87 connections at once.', 'shop.example.com']) await dialog.getByText(text).first().waitFor();
        await look(`fix-${name.toLowerCase()}`);
        await page.keyboard.press('Escape');
        await dialog.waitFor({ state: 'detached' });
      }
      // The demo has one shop, so only the last of them approves it.
      if (kind === 'narrow' && colorScheme === 'dark') onceAlone.approve = { page, look, fix, end: () => context.close() };
      await context.addCookies([{ name: 'demo-ended', value: 'yes', url: base }]);
      await page.goto('about:blank');
      await page.goto(`${base}/clients#fleet`);
      await page.getByText('Your access has ended.').waitFor();
      if (await page.getByText('shop').count() > 0) say('a server is shown after the end');
      if (await page.getByText('0 of 0').count() > 0) say('the ended page counts servers');
      await look('ended');
      await context.addCookies([{ name: 'demo-ended', value: 'no', url: base }]);
    } catch (e) { say(e.message.split('\n')[0]); }
    if (onceAlone.approve?.page !== page) await context.close();
  })));
}

(async () => {
  const server = spawn(process.execPath, [path.join(__dirname, 'serve.js')], { env: { ...process.env, PORT: port, DEMO_NOW: night, DEMO_MANUAL: '1' }, stdio: ['ignore', 'pipe', 'inherit'] });
  await new Promise(r => server.stdout.once('data', r));
  const browser = await chromium.launch(), wrong = [];
  let approve = async () => { throw new Error('was not tried'); };
  if (out) fs.mkdirSync(out, { recursive: true });
  const kinds = [['wide', { viewport: { width: 1440, height: 900 } }, '/', pages], ['narrow', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }, '/', pages], ['phone', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }, '/phone', onPhone]];
  try {
    await Promise.all(kinds.flatMap(([kind, options, start, list]) => ['light', 'dark'].map(async colorScheme => {
      const context = await browser.newContext({ locale: 'en-GB', timezoneId: 'Europe/Berlin', colorScheme, ...options }), page = await context.newPage();
      let where = '';
      const say = text => wrong.push(`${kind} ${colorScheme} ${where}: ${text}`);
      page.on('pageerror', e => say(e.message));
      // The browser itself reports an answer that is not 200, such as the demo's "this is only a demo".
      page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) say(m.text()); });
      page.setDefaultTimeout(8000);
      await page.clock.install({ time: new Date(night) });
      const open = async address => {
        where = address;
        await page.goto('about:blank');
        await page.goto(`${base}${start}#${address}`);
        await page.locator('.page > *').first().waitFor();
        await page.waitForTimeout(250);
      };
      const look = async name => {
        (await tooWide(page)).forEach(say);
        if (out) await page.screenshot({ path: path.join(out, `${kind}-${colorScheme}-${name.replaceAll('/', '_')}.png`), fullPage: !name.startsWith('dialog') });
      };
      for (const address of list) {
        try { await open(address); await look(address); } catch (e) { say(e.message.split('\n')[0]); }
      }
      try {
        await open('shop/problems');
        await page.getByLabel('Search', { exact: true }).fill('198.51.100.77');
        await page.getByText('Possible attack from 198.51.100.0/24').waitFor();
        await page.getByText('1 of 4').waitFor();
        await look('shop/problems-search');
        // It is still there after a look at something else.
        await page.evaluate(() => { location.hash = '#shop/changes'; });
        await page.getByLabel('Type').selectOption('update');
        await page.getByText('4 packages were updated').waitFor();
        if (await page.getByText('Service cron').count() > 0) say('the filter by type shows other types');
        await page.getByLabel('Date').selectOption('dates');
        await page.getByLabel('First day').fill('2026-03-12');
        await page.getByText('Nothing fits the filters.').waitFor();
        await look('shop/changes-dates');
        await button(page, 'Clear filters').click();
        await page.getByText('Service cron').waitFor();
        await page.evaluate(() => { location.hash = '#shop/problems'; });
        await page.getByText('1 of 4').waitFor();
      } catch (e) { say(`the filters: ${e.message.split('\n')[0]}`); }
      // The license asks for it.
      if (kind !== 'narrow') try {
        await open(kind === 'phone' ? 'fleet/settings' : 'fleet');
        await page.locator('a[href^="https://"]', { hasText: 'Source code' }).waitFor();
      } catch (e) { say(`the link to the source code: ${e.message.split('\n')[0]}`); }
      if (kind !== 'phone') for (const [i, [address, how, title]] of dialogs.entries()) {
        if (kind === 'narrow' && address === 'fleet' && title === 'Add a server') continue;
        try {
          await open(address);
          if (typeof how === 'string') await button(page, how).click(); else await how(page);
          where = `${address}, ${title}`;
          await page.locator('dialog[open]').and(page.getByRole(/\?$/.test(title) ? 'alertdialog' : 'dialog', { name: title })).waitFor();
          await page.waitForTimeout(150);
          await look(`dialog-${i}`);
          await page.keyboard.press('Escape');
          await page.locator('dialog[open]').waitFor({ state: 'detached' });
        } catch (e) { say(e.message.split('\n')[0]); }
      }
      // The way that matters most: read the fix, approve it, and see it work. Only once, because the demo has one shop.
      if (kind === 'phone' && colorScheme === 'dark') approve = async () => {
        await open('shop/problems/shop/demo-shop');
        await button(page, 'Approve and run').click();
        await page.getByText('Running…').first().waitFor();
        await fetch(`${base}/demo/verifying`);
        await fetch(`${base}/demo/resolved`);
        await page.getByText('The problem was gone after it.').waitFor();
        if (out) await page.screenshot({ path: path.join(out, 'phone-dark-fixed.png') });
      };
      else await context.close();
    })));
    for (const [role, names] of Object.entries(notFor)) try {
      const context = await browser.newContext({ locale: 'en-GB', timezoneId: 'Europe/Berlin' }), page = await context.newPage();
      page.setDefaultTimeout(8000);
      page.on('pageerror', e => wrong.push(`${role}: ${e.message}`));
      await page.clock.install({ time: new Date(night) });
      await context.addCookies([{ name: 'demo-role', value: role, url: base }]);
      for (const address of role === 'client' ? ofClient : pages) {
        await page.goto('about:blank');
        await page.goto(`${base}/#${address}`);
        await page.locator('.page > *').first().waitFor();
        await page.waitForTimeout(250);
        for (const name of names) if (await page.getByRole('button', { name, exact: true }).count() > 0) wrong.push(`${role} ${address}: "${name}" is offered`);
        if (role === 'client') for (const text of ['Media', 'Watchtower', 'Status pages', 'Weekly summary', 'needs you', 'need you', 'your approval']) if (await page.getByText(text).count() > 0) wrong.push(`${role} ${address}: "${text}" is shown`);
        if (address === 'shop/problems/shop/demo-shop' && role === 'operator') await button(page, 'Approve and run').waitFor();
        if (out && ['fleet', 'fleet/people', 'shop/problems/shop/demo-shop'].includes(address)) await page.screenshot({ path: path.join(out, `${role}-${address.replaceAll('/', '_')}.png`), fullPage: true });
      }
      await context.close();
    } catch (e) { wrong.push(`${role}: ${e.message.split('\n')[0]}`); }
    try {
      const context = await browser.newContext({ viewport: { width: 390, height: 844 } }), page = await context.newPage();
      page.setDefaultTimeout(8000);
      await context.addCookies([{ name: 'demo-role', value: 'nobody', url: base }]);
      await page.goto(base);
      await page.getByLabel('Dashboard token').waitFor();
      if (out) await page.screenshot({ path: path.join(out, 'sign-in-token.png') });
      await button(page, 'Sign in with an account').click();
      await page.getByLabel('Password').waitFor();
      if (out) await page.screenshot({ path: path.join(out, 'sign-in-account.png') });
      await page.goto('about:blank');
      await page.goto(`${base}/#join/00112233445566778899aabbccddeeff`);
      await page.getByText('Hello dora').waitFor();
      if (out) await page.screenshot({ path: path.join(out, 'sign-in-code.png') });
      await context.close();
    } catch (e) { wrong.push(`signing in: ${e.message.split('\n')[0]}`); }
    const onceAlone = {};
    await checkEntrance(browser, wrong, onceAlone);
    try { await approve(); } catch (e) { wrong.push(`approving: ${e.message.split('\n')[0]}`); }
    // The same as somebody of a client.
    try {
      await fetch(`${base}/demo/waiting`);
      const { page, look, fix, end } = onceAlone.approve;
      await page.goto('about:blank');
      await page.goto(fix);
      await button(page, 'Approve').click();
      await button(page, 'Approve with your passkey').click();
      await page.getByText('shop-reports was restarted and is running.').first().waitFor();
      await page.getByText('Running…').first().waitFor();
      await fetch(`${base}/demo/verifying`);
      await fetch(`${base}/demo/resolved`);
      await page.getByText('The problem was gone after it.').waitFor();
      await look('fixed');
      await end();
    } catch (e) { wrong.push(`approving as a client: ${e.message.split('\n')[0]}`); }
  } finally {
    await browser.close();
    server.kill();
  }
  if (wrong.length > 0) { console.error([...new Set(wrong)].join('\n')); process.exitCode = 1; } else console.log('Every page and dialog works.');
})().catch(e => { console.error(e); process.exitCode = 1; });
