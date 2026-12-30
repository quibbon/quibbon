'use strict';
// Started by HostedAttackTests.cs. A hub that was broken into gives lists to the real approval page.
const fs = require('fs'), path = require('path'), { execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const here = path.join(__dirname, '../../approve'), approve = 'https://approve.example.test';

(async () => {
  const browser = await chromium.launch({ channel: process.platform === 'win32' ? 'msedge' : undefined }), wrong = [];
  const expect = (name, is) => { console.log(`${is ? 'ok   ' : 'WRONG'} ${name}`); if (!is) wrong.push(name); };
  const context = await browser.newContext();
  await context.route('**/*', route => {
    const url = new URL(route.request().url()), name = url.pathname.slice(1) || 'index.html';
    if (url.origin !== approve) return route.fulfill({ contentType: 'text/html', body: '<p>the app' });
    if (name === 'settings.js') return route.fulfill({ contentType: 'text/javascript', body: "export const settings = { domain: 'example.test', app: 'https://care.example.test', hub: '', installer: '' };" });
    const file = path.join(here, name);
    return fs.existsSync(file) ? route.fulfill({ contentType: name.endsWith('.js') ? 'text/javascript' : name.endsWith('.css') ? 'text/css' : 'text/html', body: fs.readFileSync(file) }) : route.fulfill({ status: 404 });
  });
  const page = await context.newPage();
  page.setDefaultTimeout(10000);
  const cdp = await context.newCDPSession(page);
  await cdp.send('WebAuthn.enable');
  await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } });
  try {
    await page.goto(`${approve}/`);
    const make = () => page.evaluate(async () => {
      const b64 = b => btoa(String.fromCharCode(...new Uint8Array(b))).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
      const key = await navigator.credentials.create({ publicKey: { rp: { id: 'example.test', name: 'x' }, user: { id: crypto.getRandomValues(new Uint8Array(16)), name: 'x', displayName: 'x' }, challenge: new Uint8Array(32), pubKeyCredParams: [{ type: 'public-key', alg: -7 }], authenticatorSelection: { residentKey: 'required', userVerification: 'required' } } });
      return { id: b64(key.rawId), key: b64(key.response.getPublicKey()) };
    });
    const mia = await make(), max = await make();
    const show = async (version, text) => {
      await page.goto('about:blank');
      await page.goto(`${approve}/#people/${Buffer.from(JSON.stringify({ team: 'a', version, text, me: 'mia', keys: [mia.id] })).toString('base64url')}`);
    };
    const own = `owner mia ${mia.id}.${mia.key}`;
    await show(1, `${own}\napprover max ${max.id}.${max.key}`);
    await page.locator('#compared').check();
    await page.click('#people-sign');
    await page.waitForURL('https://care.example.test/**');
    await show(2, `${own}\napprover max ${max.id}.${max.key}`);
    await page.locator('#people-sign').waitFor();
    expect('the same people need no comparing', await page.locator('#people-sign').isEnabled());
    await show(3, `${own}\nowner anna ${max.id}.${max.key}`);
    await page.locator('#people-sign').waitFor();
    expect('the passkey of max as that of anna has to be compared', await page.locator('#people-sign').isDisabled());
    await show(4, `${own}\nowner max ${max.id}.${max.key}`);
    await page.locator('#people-sign').waitFor();
    expect('max as an owner is marked too', await page.locator('#people-sign').isDisabled());
    await show(2147483647, own);
    await page.locator('#problem:not(:empty), #people-sign').filter({ visible: true }).first().waitFor();
    expect('a number after which no list can follow is not signed', !await page.locator('#people-sign').isVisible());
  } finally { await browser.close(); }
  if (wrong.length) { console.error(`WRONG: ${wrong.join(', ')}`); process.exit(1); }
})().catch(e => { console.error(e); process.exit(1); });
