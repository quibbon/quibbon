'use strict';
// Remakes the pictures of the website from the demo, with invented servers: node website/pictures.js
// It needs Playwright (npm install -g playwright), and writes into website/img. The website itself does not use this file.
const path = require('path'), fs = require('fs'), { spawn, execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const out = path.join(__dirname, 'img'), port = 5096, base = `http://127.0.0.1:${port}`, night = '2026-03-12T01:13:20Z';
const month = async page => { await page.getByRole('button', { name: '30 days' }).click(); await page.getByText('Disk', { exact: true }).waitFor(); };
const problem = '#shop/problems/shop/demo-shop';
/** The card with this title. */
const card = title => page => page.locator('.card', { has: page.getByRole('heading', { name: title, exact: true }) }).last().boundingBox();
const until = (locator, box, less = 0) => async page => ({ ...box, height: Math.round((await locator(page).boundingBox()).y) - box.y - less });
// The pictures of the story lie on each other, so they all have the same size.
const step = async () => ({ x: 0, y: 58, width: 720, height: 700 });

// The states of the demo, one after the other, and the pictures of each: name, address, size of the window, what of it, pixels per point.
// The menu is left out, because it also lists the server of the hub.
const stages = {
  quiet: [
    ['step-fine', '/#fleet', [720, 1300], step, 1.5],
    ['step-fine-small', '/phone#fleet', [390, 1300], async () => ({ x: 0, y: 0, width: 390, height: 440 }), 2],
    ['websites', '/#fleet', [500, 2600], card('Websites'), 2],
  ],
  investigating: [
    ['step-search', `/${problem}`, [720, 1300], step, 1.5],
    ['step-search-small', `/phone${problem}`, [390, 1700], card('What was found on the way'), 2],
  ],
  waiting: [
    ['overview', '/#fleet', [1100, 1300], until(p => p.locator('.card tr', { hasText: 'watchtower' }).first(), { x: 240, y: 58, width: 860 }), 1.5],
    ['overview-small', '/phone#fleet', [390, 1300], until(p => p.locator('.page').getByText('watchtower').locator('visible=true').first(), { x: 0, y: 0, width: 390 }, 14), 2],
    ['step-fix', `/${problem}`, [720, 1300], step, 1.5],
    ['fix', `/${problem}`, [560, 1700], async page => page.locator('.card', { hasText: 'Approve and run' }).last().boundingBox(), 2],
    ['phone', `/phone${problem}`, [390, 844], async () => ({ x: 0, y: 0, width: 390, height: 844 }), 1.8],
    ['disk', '/#media/overview', [550, 2600], card('Disk'), 2, month],
    ['services', '/#mail/overview', [500, 2600], card('Services'), 2],
  ],
  running: [],
  resolved: [
    ['step-solved', `/${problem}`, [720, 1300], step, 1.5],
    ['solved-small', `/${problem}`, [390, 1700], card('What was proposed'), 2],
  ],
};

(async () => {
  const server = spawn(process.execPath, [path.join(__dirname, '../docs/demo/serve.js')], { env: { ...process.env, PORT: port, DEMO_NOW: night, DEMO_MANUAL: '1' }, stdio: ['ignore', 'pipe', 'inherit'] });
  let browser;
  try {
    await new Promise((done, fail) => { server.stdout.once('data', done); server.once('exit', code => fail(new Error(`The demo ended with ${code}.`))); });
    browser = await chromium.launch();
    const studio = await (await browser.newContext()).newPage();
    const webp = async (png, file) => {
      const data = await studio.evaluate(async source => {
        const image = new Image();
        image.src = source;
        await image.decode();
        const canvas = Object.assign(document.createElement('canvas'), { width: image.width, height: image.height });
        canvas.getContext('2d').drawImage(image, 0, 0);
        return canvas.toDataURL('image/webp', .74);
      }, `data:image/png;base64,${png.toString('base64')}`);
      fs.writeFileSync(path.join(out, file), Buffer.from(data.split(',')[1], 'base64'));
      const { width, height } = { width: png.readUInt32BE(16), height: png.readUInt32BE(20) };
      console.log(`${file} ${width}x${height} ${Math.round(fs.statSync(path.join(out, file)).size / 1024)} KB`);
    };
    let overview;
    for (const [stage, pictures] of Object.entries(stages)) {
      await fetch(`${base}/demo/${stage}`);
      await Promise.all(pictures.flatMap(([name, address, [width, height], what, deviceScaleFactor, act]) => ['light', 'dark'].map(async colorScheme => {
        const isSmall = width === 390, context = await browser.newContext({ locale: 'en-GB', timezoneId: 'Europe/Berlin', viewport: { width, height }, deviceScaleFactor, colorScheme, isMobile: isSmall, hasTouch: isSmall });
        // Somebody who may approve, but not change the settings.
        await context.addCookies([{ name: 'demo-role', value: 'operator', url: base }]);
        const page = await context.newPage();
        page.setDefaultTimeout(8000);
        await page.clock.install({ time: new Date(night) });
        await page.goto(base + address);
        await page.locator('.page > *').first().waitFor();
        if (act) await act(page);
        await page.waitForTimeout(500);
        const picture = await page.screenshot({ clip: await what(page) });
        if (name === 'overview' && colorScheme === 'light') overview = picture;
        await webp(picture, `${name}-${colorScheme}.webp`);
        await context.close();
      })));
    }
    // What other sites show with a link to the page. Not all of them read WebP.
    const file = name => fs.readFileSync(path.join(__dirname, name)).toString('base64');
    await studio.setViewportSize({ width: 1200, height: 630 });
    await studio.setContent(`<style>@font-face { font-family: Inter; font-weight: 100 900; src: url(data:font/woff2;base64,${file('fonts/inter-latin.woff2')}) }
      body { margin: 0; height: 630px; overflow: hidden; background: linear-gradient(150deg, #0a1240, #0a2850 50%, #0b4f58); color: #fff; font: 700 52px/1.15 Inter; letter-spacing: -.02em }
      div { position: absolute; left: 64px; top: 64px; width: 440px } div img { width: 110px; display: block; margin-bottom: 48px } p { font: 500 26px/1.4 Inter; color: #b9cfdd; letter-spacing: 0; margin: 28px 0 0 }
      body > img { position: absolute; left: 560px; top: 64px; width: 760px; border-radius: 12px }</style>
      <div><img src="data:image/svg+xml;base64,${file('img/logo-dark.svg')}">Looks after your servers. Asks before it acts.<p>quibbon.com</p></div><img src="data:image/png;base64,${overview.toString('base64')}">`);
    await studio.evaluate(() => document.fonts.ready);
    await studio.screenshot({ path: path.join(out, 'share.jpg'), type: 'jpeg', quality: 82 });
  } finally {
    if (browser) await browser.close();
    server.kill();
  }
})().catch(e => { console.error(e); process.exitCode = 1; });
