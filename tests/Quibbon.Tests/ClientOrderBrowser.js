'use strict';
// Started by ClientOrderBrowserTests.cs.
const fs = require('fs'), path = require('path'), { execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const [, , care, approve, mia, eva, max] = process.argv, out = process.env.PICTURES, here = path.join(__dirname, '../../approve');

(async () => {
  const at = new URL(care), wrong = [];
  const browser = await chromium.launch({ channel: process.platform === 'win32' ? 'msedge' : undefined, args: [`--host-resolver-rules=MAP ${at.hostname} 127.0.0.1`, '--ignore-certificate-errors'] });
  const expect = (name, got, want) => { const ok = want.test(String(got)); console.log(`${ok ? 'ok   ' : 'WRONG'} ${name}: ${String(got).replaceAll('\n', ' | ').slice(0, 300)}`); if (!ok) wrong.push(name); };
  /** One person with a device of their own. */
  async function person(size) {
    const context = await browser.newContext({ viewport: size, ignoreHTTPSErrors: true });
    await context.route(`${approve}/**`, route => {
      const name = new URL(route.request().url()).pathname.slice(1) || 'index.html';
      if (name === 'settings.js') return route.fulfill({ contentType: 'text/javascript', body: `export const settings = { domain: 'example.com', app: '${care}', hub: '' };` });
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
  const signIn = async (page, code) => {
    await page.goto(`${care}/#join/${code}`);
    await page.getByRole('button', { name: 'Create a passkey' }).click();
    await page.getByRole('heading', { name: 'All servers' }).or(page.getByRole('navigation').first()).first().waitFor();
  };
  const problem = async page => { await page.goto(`${care}/#bikes/problems/bikes/i1`); await page.getByRole('heading', { name: 'A question', level: 1 }).waitFor(); };
  try {
    const owner = await person({ width: 1280, height: 900 });
    await owner.goto(`${approve}/#new`);
    await owner.fill('#name', 'mia');
    await owner.click('#create');
    await owner.waitForFunction(() => document.getElementById('line').textContent);
    const trusted = new Promise(r => process.stdin.once('data', r));
    console.log(`TRUST ${await owner.locator('#line').innerText()}`);
    await trusted;

    await signIn(owner, mia);
    await problem(owner);
    await owner.getByRole('button', { name: 'Approve' }).first().waitFor();
    await picture(owner, 'owner-problem');
    const place = owner.url();
    // To the approval page, and back without signing.
    await owner.getByRole('button', { name: 'Approve' }).first().click();
    await owner.locator('#sign').waitFor();
    expect('the approval page shows the fix', await owner.locator('#text').innerText(), /Restart the service nginx[^]*Action: restart_service/);
    await picture(owner, 'owner-signs');
    await owner.click('#back');
    await owner.getByRole('heading', { name: 'A question', level: 1 }).waitFor();
    expect('"Go back" leads to where it was', owner.url() === place, /true/);
    await owner.getByRole('button', { name: 'Approve' }).first().click();
    await owner.locator('#sign').waitFor();
    await owner.goBack();
    await owner.getByRole('button', { name: 'Approve' }).first().waitFor();
    expect('and so does the browser', owner.url() === place && await owner.getByRole('button', { name: 'Approve' }).first().isEnabled(), /true/);

    await owner.getByRole('button', { name: 'Approve' }).first().click();
    await owner.locator('#sign').click();
    await owner.getByText('nginx was restarted').first().waitFor();
    expect('the fix ran, and the page is where it was', owner.url() === place, /true/);
    await picture(owner, 'owner-done');
    expect('nothing is kept', await owner.evaluate(() => sessionStorage.length), /^0$/);
    await owner.getByRole('button', { name: 'Decline' }).first().click();
    await owner.locator('#sign').waitFor();
    expect('declining is signed as declining', await owner.locator('#question').innerText(), /[Dd]ecline/);
    await owner.click('#sign');
    await owner.getByText('Declined. Nothing was done').first().waitFor();

    // A link with a signature from somewhere else.
    await owner.goto('about:blank');
    await owner.goto(`${care}/#signed/${Buffer.from(JSON.stringify({ id: 'a', clientData: 'a', authenticatorData: 'a', signature: 'a', number: 'a', choice: 'approve' })).toString('base64url')}`);
    await owner.getByText('nothing here that waits').waitFor();
    expect('a signature that nobody asked for is not sent', owner.url(), /#$|test:\d+\/$/);

    await owner.goto(`${care}/#bikes/safety`);
    const mode = owner.getByLabel('What restart_service may do');
    await mode.waitFor();
    await picture(owner, 'owner-safety');
    await mode.selectOption('off');
    await owner.locator('#sign').waitFor();
    expect('the mode is on the approval page', await owner.locator('#text').innerText(), /restart_service/);
    await owner.click('#sign');
    await owner.waitForFunction(() => document.querySelector('select.mode')?.value === 'off');
    expect('the mode has changed', await mode.inputValue(), /^off$/);

    // The server tries what it should watch. When that does not work, whoever wants it anyway signs once more.
    await owner.goto(`${care}/#bikes/watched`);
    await owner.getByRole('main').getByRole('button', { name: 'Add', exact: false }).filter({ hasText: /add/i }).first().click();
    await owner.fill('#watch-url', 'http://127.0.0.1:9/');
    await owner.fill('#watch-name', 'shop');
    await owner.getByRole('button', { name: 'Try and save' }).click();
    await owner.locator('#sign').waitFor();
    expect('what will be watched is on the approval page', await owner.locator('#text').innerText(), /127\.0\.0\.1:9/);
    await owner.click('#sign');
    const doubt = owner.getByRole('alertdialog');
    await doubt.waitFor();
    expect('the server has doubts', await doubt.innerText(), /The website shop/);
    await picture(owner, 'owner-doubt');
    await doubt.locator('button').last().click();
    await owner.locator('#sign').waitFor();
    expect('the second signature says so', await owner.locator('#text').innerText(), /anyway: true/);
    await owner.click('#sign');
    await owner.getByText('shop', { exact: true }).first().waitFor();
    await picture(owner, 'owner-watched');

    for (const [name, code, may] of [['eva', eva, true], ['max', max, false]]) {
      const page = await person({ width: 390, height: 844 });
      await signIn(page, code);
      await problem(page);
      expect(`${name} may ask the AI`, await page.getByLabel('Ask or give a hint').count() > 0, new RegExp(may));
      await page.goto(`${care}/#bikes/safety`);
      await page.getByRole('heading', { name: /may do here/ }).waitFor();
      expect(`${name} cannot choose modes`, await page.locator('select.mode').count(), /^0$/);
      expect(`${name} sees who can`, await page.getByText('An owner of this server chooses').count(), /^1$/);
      await picture(page, `${name}-safety`);
      await page.goto(`${care}/#fleet/people`);
      expect(`${name}: what the account may do`, await page.getByText('You see the servers of').innerText(), may ? /approve or decline fixes/ : /change nothing/);
    }
  } catch (e) { wrong.push(e.message); for (const c of browser.contexts()) for (const p of c.pages()) { console.log(p.url().slice(0, 200)); await picture(p, 'failed'); } } finally { await browser.close(); }
  if (wrong.length) { console.error(`WRONG: ${wrong.join('; ')}`); process.exit(1); }
  console.log('All as expected.');
  process.exit(0);
})();
