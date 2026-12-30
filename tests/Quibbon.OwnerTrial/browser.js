'use strict';
// Goes through the whole trial in a browser with a simulated passkey, and fails when something gets through that should not. Needs Playwright.
//   node tests/Quibbon.OwnerTrial/browser.js [folder for pictures]     (after dotnet build tests/Quibbon.OwnerTrial)
const path = require('path'), { spawn, execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
// With HUB and PAGE it tries one that runs already, and with AT (such as 127.0.0.1:8443) it finds both names there, whatever their certificate.
const { HUB, PAGE, AT } = process.env, hub = HUB ?? 'http://localhost:5611', approve = PAGE ?? 'http://localhost:5612', out = process.argv[2];
const dll = path.join(__dirname, 'bin/Debug/net10.0/Quibbon.OwnerTrial.dll');

(async () => {
  const server = HUB ? null : spawn('dotnet', [dll, '5611', '5612'], { stdio: ['ignore', 'pipe', 'inherit'] }), wrong = [];
  if (server) await Promise.race([new Promise(r => server.stdout.once('data', r)), new Promise((_, no) => setTimeout(() => no(new Error('The trial did not start')), 20000))]);
  const browser = await chromium.launch({ channel: process.platform === 'win32' ? 'msedge' : undefined, args: AT ? [`--host-resolver-rules=MAP *.quibbon.com ${AT}`, '--ignore-certificate-errors'] : [] });
  const expect = (name, got, want) => { const ok = want.test(got); console.log(`${ok ? 'ok   ' : 'WRONG'} ${name}: ${got.replaceAll('\n', ' | ')}`); if (!ok) wrong.push(name); };
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    page.setDefaultTimeout(8000);
    page.on('pageerror', e => wrong.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) wrong.push(m.text()); });
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('WebAuthn.enable');
    const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } });
    const picture = name => out ? page.screenshot({ path: path.join(out, `${name}.png`) }) : null;
    const result = async () => { await page.waitForFunction(() => document.getElementById('result')?.textContent); return page.locator('#result').innerText(); };
    // Its buttons work once it knows the address of the approval page.
    const openHub = async () => { await page.goto(hub); await page.locator('#new[href]').waitFor(); };
    const makeKey = async name => {
      await page.goto('about:blank');
      await page.goto(`${approve}/#new`);
      await page.fill('#name', name);
      await page.click('#create');
      await page.locator('#line').waitFor();
      return page.locator('#line').innerText();
    };
    const line = await makeKey('anna');
    await picture('new');
    await openHub();
    await page.fill('#line', line);
    await page.click('#trust');
    expect('the key is trusted', await result(), /trusts this passkey/);

    const decide = async (kind, choice) => {
      await openHub();
      await page.selectOption('#hub', kind);
      await page.click(`#${choice}`);
      if (kind === 'page') return result();
      await page.locator('#sign').waitFor();
      await picture(`${kind || 'honest'}-${choice}`);
      await page.click('#sign');
      return result();
    };
    expect('approve', await decide('', 'approve'), /^Accepted: anna chose to approve "Restart the service nginx\."$/);
    expect('decline', await decide('', 'decline'), /^Accepted: anna chose to decline/);
    expect('another text', await decide('text', 'approve'), /^Refused: Something else/);
    expect('another server', await decide('machine', 'approve'), /^Refused: Something else/);
    expect('decline into approve', await decide('choice', 'decline'), /^Refused: Something else/);
    expect('approve into decline', await decide('choice', 'approve'), /^Refused: Something else/);
    expect('made up number', await decide('number', 'approve'), /^Refused: It took too long/);
    expect("the hub's own page", await decide('page', 'approve'), /^Refused: It was signed on another page/);
    expect('twice', await decide('twice', 'approve'), /^Accepted: .*\nRefused: This signature was used already/);

    const open = async fix => { await page.goto('about:blank'); await page.goto(`${approve}/#${Buffer.from(JSON.stringify(fix)).toString('base64url')}`); };
    const fix = { server: 'a'.repeat(64), machine: 'shop', number: 'x', subject: 's', choice: 'approve', text: 'Restart\u202e nginx\u200b.<img src=x onerror=alert(1)>', keys: [] };
    await open(fix);
    expect('hidden characters are shown', await page.locator('#text').innerText(), /^Restart⟦U\+202E⟧ nginx⟦U\+200B⟧\.<img/);
    expect('and there is a warning', String(await page.locator('#strange').isVisible()), /true/);
    await picture('strange');
    for (const [name, change] of [['no text', { text: ' ' }], ['another choice', { choice: 'constructor' }], ['half a character', { text: '\ud800' }], ['a missing part', { machine: undefined }]]) {
      await open({ ...fix, ...change });
      expect(name, String(await page.locator('#nothing').isVisible() && !await page.locator('#decide').isVisible()), /true/);
    }
    // A frame of another site must stay empty or refuse.
    await openHub();
    const shown = await page.evaluate(async url => { const f = document.createElement('iframe'); f.src = url; document.body.append(f); await new Promise(r => { f.onload = r; setTimeout(r, 3000); }); return f.contentDocument === null; }, `${approve}/`);
    const inside = page.frames().find(f => f !== page.mainFrame());
    const visible = inside ? await inside.locator('#sign').count().catch(() => 0) : 0;
    expect('inside another page', String(shown && visible === 0), /true/);
    wrong.splice(0, wrong.length, ...wrong.filter(w => !/frame-ancestors/.test(w)));
    await cdp.send('WebAuthn.setUserVerified', { authenticatorId, isUserVerified: false });
    await openHub();
    await page.click('#approve');
    await page.locator('#sign').click();
    await page.locator('#problem').waitFor();
    expect('without face or finger', await page.locator('#problem').innerText(), /Nothing was approved|did not work/);
  } finally {
    await browser.close();
    server?.kill();
  }
  if (wrong.length) { console.error(`\nWRONG: ${wrong.join('; ')}`); process.exit(1); }
  console.log('\nAll as expected.');
})().catch(e => { console.error(e); process.exit(1); });
