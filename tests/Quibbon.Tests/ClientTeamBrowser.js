'use strict';
// Started by ClientTeamBrowserTests.cs.
const fs = require('fs'), path = require('path'), { execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const [, , care, approve, hub, mia, dashboard, token] = process.argv, out = process.env.PICTURES, here = path.join(__dirname, '../../approve');

(async () => {
  const at = new URL(care), wrong = [];
  const browser = await chromium.launch({ channel: process.platform === 'win32' ? 'msedge' : undefined, args: [`--host-resolver-rules=MAP ${at.hostname} 127.0.0.1`, '--ignore-certificate-errors'] });
  const expect = (name, got, want) => { const ok = want.test(String(got)); console.log(`${ok ? 'ok   ' : 'WRONG'} ${name}: ${String(got).replaceAll('\n', ' | ').slice(0, 300)}`); if (!ok) wrong.push(name); };
  async function person(size) {
    const context = await browser.newContext({ viewport: size, ignoreHTTPSErrors: true });
    await context.route(`${approve}/**`, route => {
      const name = new URL(route.request().url()).pathname.slice(1) || 'index.html';
      if (name === 'settings.js') return route.fulfill({ contentType: 'text/javascript', body: `export const settings = { domain: 'example.test', app: '${care}', hub: '${hub}', installer: 'https://get.example.test/get.sh' };` });
      const file = path.join(here, name);
      if (!fs.existsSync(file)) return route.fulfill({ status: 404 });
      return route.fulfill({ contentType: name.endsWith('.js') ? 'text/javascript' : name.endsWith('.css') ? 'text/css' : 'text/html', body: fs.readFileSync(file) });
    });
    const page = await context.newPage();
    page.setDefaultTimeout(10000);
    page.on('pageerror', e => wrong.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) wrong.push(m.text()); });
    const cdp = await context.newCDPSession(page);
    await cdp.send('WebAuthn.enable');
    await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } });
    return page;
  }
  const picture = (page, name) => out ? page.screenshot({ path: path.join(out, `${name}.png`), fullPage: true }) : null;
  const join = async (page, link) => {
    await page.goto(link);
    await page.getByRole('button', { name: 'Create a passkey' }).click();
    await page.getByRole('navigation').first().waitFor();
  };
  /** The other side of this test does something, and says when it is done. */
  const tell = line => { const done = new Promise(r => process.stdin.once('data', r)); console.log(line); return done; };
  try {
    const owner = await person({ width: 1280, height: 900 });
    await join(owner, `${care}/#join/${mia}`);
    await owner.getByRole('main').getByRole('button', { name: 'Add a server' }).click();
    await owner.fill('#own-name', 'web1');
    await picture(owner, 'team-add-server');
    await owner.getByRole('button', { name: 'Go on' }).click();
    await owner.locator('#people-sign').waitFor();
    expect('the approval page says who will have a say', await owner.locator('#list').innerText(), /^mia decides everything/);
    expect('with one passkey, there is nothing to compare', await owner.locator('#compared-line').isVisible(), /false/);
    await picture(owner, 'team-approve-server');
    await owner.click('#people-sign');
    await owner.locator('#install').waitFor();
    const command = await owner.locator('#install').innerText();
    expect('the command', command, /^curl -fsSL https:\/\/get\.example\.test\/get\.sh \| sudo sh -s -- --hub hub\.example\.test:5089\/[0-9a-f]{64} --owner 'mia=[\w-]+\.[\w-]+' --list 1 --act --link 'https:\/\/care\.example\.test:\d+\/#server\/[0-9a-f]{32}'$/);
    await picture(owner, 'team-command');
    await tell(`COMMAND ${command}`);
    await owner.click('#ran');
    await owner.getByText('web1 is here').waitFor();
    await owner.getByRole('link', { name: 'web1' }).first().waitFor();
    expect('the server is on the page', owner.url(), /#fleet\/overview$/);
    await picture(owner, 'team-server-here');

    await owner.goto(`${care}/#fleet/people`);
    await owner.getByRole('button', { name: 'Add a person' }).click();
    await owner.fill('#member-name', 'max');
    await owner.getByLabel('Can approve').check();
    await picture(owner, 'team-add-person');
    await owner.getByRole('button', { name: 'Add with your passkey' }).click();
    const link = await owner.locator('dialog pre, [role=dialog] pre').innerText();
    await owner.getByRole('button', { name: 'Close' }).first().click();
    const max = await person({ width: 390, height: 844 });
    await join(max, link);
    await max.goto(`${care}/#fleet/people`);
    await max.getByRole('button', { name: 'Show my code' }).click();
    await max.locator('#show-code').click();
    await max.locator('#my-code').waitFor();
    const code = await max.locator('#my-code').innerText();
    expect('the code of max', code, /^[0-9a-hjkmnp-tv-z]{4}( [0-9a-hjkmnp-tv-z]{4}){3}$/);
    await picture(max, 'team-my-code');
    await max.click('#code-back');

    // The overview says that a signature is missing.
    await owner.goto(`${care}/#fleet/overview`);
    await owner.reload();
    await owner.getByRole('link', { name: 'Look at the list and sign it' }).click();
    await owner.getByText('They do not accept anything yet from: max.').waitFor();
    await picture(owner, 'team-people');
    await owner.getByRole('button', { name: 'Look at the list and sign it' }).click();
    await owner.locator('#people-sign').waitFor();
    expect('max is new, with the same code', (await owner.locator('#list code').allInnerTexts()).join(';') === code, /true/);
    expect('mia is known here', await owner.locator('#list li').first().innerText(), /^mia decides everything, also who is on this list, with one passkey$/);
    expect('nothing is signed before comparing', await owner.locator('#people-sign').isDisabled(), /true/);
    await picture(owner, 'team-sign-list');
    await owner.click('#people-back');
    await owner.getByRole('button', { name: 'Look at the list and sign it' }).click();
    await owner.locator('#compared').check();
    await owner.click('#people-sign');
    await owner.getByText('Signed. Your servers get the new list').waitFor();
    await owner.getByRole('button', { name: 'Look at the list and sign it' }).waitFor({ state: 'detached' });
    expect('back on the people', owner.url(), /#fleet\/people$/);
    expect('no order is kept', await owner.evaluate(() => sessionStorage.length), /^0$/);
    await tell('PASS');

    // With the passkey from the invitation, on a server that heard of it only from the list.
    await max.goto(`${care}/#web1/problems/web1/i1`);
    await max.getByRole('button', { name: 'Approve' }).first().click();
    await max.click('#sign');
    await max.getByText('nginx was restarted').first().waitFor();

    await owner.getByLabel('Role of max').selectOption('look');
    await owner.getByRole('button', { name: 'Yes, change it' }).click();
    await owner.getByRole('button', { name: 'Look at the list and sign it' }).click();
    await owner.locator('#people-sign').waitFor();
    expect('the list without max', await owner.locator('#list').innerText(), /^mia[^\n]*$/);
    await owner.click('#people-sign');
    await owner.getByText('Signed. Your servers get the new list').waitFor();
    await tell('PASS');

    // The people who run the hub see that the server is there, and into it only while the owner lets them.
    const team = await person({ width: 1280, height: 900 });
    await team.goto(dashboard);
    await team.locator('input[type=password]').fill(token);
    await team.keyboard.press('Enter');
    await team.getByText('Only its customer sees more').filter({ visible: true }).first().waitFor();
    expect('no server to add', await team.getByRole('button', { name: 'Add a server' }).count(), /^0$/);
    await picture(team, 'customers-fleet-closed');
    await team.goto(`${dashboard}/#web1/overview`);
    await team.getByRole('heading', { name: 'Only Miller Bikes sees into this server' }).waitFor();
    await picture(team, 'customers-server-closed');
    await owner.getByLabel('For', { exact: true }).selectOption('7');
    await owner.getByRole('button', { name: 'Let them look' }).click();
    await owner.getByText('They may look into your servers until').waitFor();
    await picture(owner, 'customers-let-look');
    await team.getByRole('navigation', { name: 'Parts of this server' }).waitFor();
    await picture(team, 'customers-server-open');
    await team.goto(`${dashboard}/#fleet/people`);
    await team.getByText('Your team may look into the servers until').waitFor();
    await picture(team, 'customers-people');
    await owner.getByRole('button', { name: 'End it now' }).click();
    await owner.getByRole('button', { name: 'Let them look' }).waitFor();
    await owner.reload();
    await owner.getByText('looked into this server').first().waitFor();
    await team.goto(`${dashboard}/#web1/overview`);
    await team.getByRole('heading', { name: 'Only Miller Bikes sees into this server' }).waitFor();

    // The command once more, for a server that is there.
    await owner.getByRole('button', { name: 'More for web1' }).click();
    await owner.getByRole('menuitem', { name: 'Run the command again' }).click();
    await owner.locator('#people-sign').click();
    await owner.locator('#install').waitFor();
    expect('the newest list is in the command', await owner.locator('#install').innerText(), / --list 3 /);
    await owner.goto(`${care}/#fleet/people`);

    // Links from somewhere else.
    await owner.goto('about:blank');
    await owner.goto(`${care}/#people/${Buffer.from('{"version":9}').toString('base64url')}`);
    await owner.getByText('nothing here that waits').waitFor();
    for (const hash of ['people/e30', 'add/e30', 'code/W10', 'add/', `people/${Buffer.from(JSON.stringify({ team: 'a', version: 1, text: 'owner mia a.b\nowner evil <b>x</b>', keys: ['a'] })).toString('base64url')}`]) {
      await owner.goto('about:blank');
      await owner.goto(`${approve}/#${hash}`);
      await owner.locator('#nothing:not([hidden]), #problem:not(:empty)').first().waitFor();
      expect(`nothing to sign at ${hash.slice(0, 12)}`, await owner.locator('#people-sign, #show-code, #install').filter({ visible: true }).count(), /^0$/);
    }
    // A list on which another passkey stands in the owner's place.
    const key = command.match(/'mia=([\w-]+)\.([\w-]+)'/), other = key[2].slice(0, -4) + 'AAAA';
    await owner.goto('about:blank');
    await owner.goto(`${approve}/#add/${Buffer.from(JSON.stringify({ team: 'a', version: 9, text: `owner mia ${key[1]}.${other}`, me: 'mia', keys: [key[1]], code: 'a'.repeat(32) })).toString('base64url')}`);
    await owner.click('#people-sign');
    await owner.getByText('Nothing was signed').waitFor();
    expect('no command with a passkey that is not proven', await owner.locator('#install').isVisible(), /false/);
  } catch (e) { wrong.push(e.message); for (const c of browser.contexts()) for (const p of c.pages()) { console.log(p.url().slice(0, 200)); await picture(p, 'failed'); } } finally { await browser.close(); }
  if (wrong.length) { console.error(`WRONG: ${wrong.join('; ')}`); process.exit(1); }
  console.log('All as expected.');
  process.exit(0);
})();
