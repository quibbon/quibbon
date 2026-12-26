'use strict';
// Takes the screenshots for the README from the demo. It needs Playwright (npm install -g playwright), and writes into docs/images.
const path = require('path'), { spawn, execSync } = require('child_process');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const out = path.join(__dirname, '../images'), port = 5098, base = `http://127.0.0.1:${port}`, night = '2026-03-12T01:13:20Z';

(async () => {
  const server = spawn(process.execPath, [path.join(__dirname, 'serve.js')], { env: { ...process.env, PORT: port, DEMO_NOW: night, DEMO_MANUAL: '1' }, stdio: ['ignore', 'pipe', 'inherit'] });
  await new Promise(r => server.stdout.once('data', r));
  const browser = await chromium.launch();
  try {
    const wrong = [];
    const open = async (options, address) => {
      const context = await browser.newContext({ locale: 'en-GB', timezoneId: 'Europe/Berlin', deviceScaleFactor: 2, ...options }), page = await context.newPage();
      page.on('pageerror', e => wrong.push(`${address}: ${e.message}`));
      await page.clock.install({ time: new Date(night) });
      await page.goto(base + address);
      await page.waitForSelector('#content > *');
      await page.waitForTimeout(500);
      return page;
    };
    const wide = { viewport: { width: 1360, height: 850 } }, small = { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true };
    for (const colorScheme of ['dark', 'light']) {
      const shot = async (options, address, name) => { const page = await open({ ...options, colorScheme }, address); await page.screenshot({ path: path.join(out, `${name}-${colorScheme}.png`) }); await page.context().close(); };
      await shot(wide, '/#fleet', 'servers');
      await shot(wide, '/#shop/overview/shop/demo-shop', 'problem');
      await shot(wide, '/#shop/changes', 'changes');
      const month = await open({ ...wide, colorScheme }, '/#media/overview');
      await month.getByRole('button', { name: '30 days' }).click();
      await month.getByText('Disk', { exact: true }).waitFor();
      await month.screenshot({ path: path.join(out, `history-${colorScheme}.png`) });
      await month.context().close();
      await shot(small, '/phone#fleet', 'phone-servers');
      await shot(small, '/phone#shop/problems/shop/demo-shop', 'phone-problem');
      await fetch(`${base}/demo/running`);
      await fetch(`${base}/demo/resolved`);
      await shot(wide, '/#shop/watched', 'watched');
      await shot(small, '/phone#shop/problems/shop/demo-shop', 'phone-fixed');
      await fetch(`${base}/demo/reset`);
    }
    if (wrong.length > 0) throw new Error(wrong.join('\n'));
  } finally {
    await browser.close();
    server.kill();
  }
})().catch(e => { console.error(e); process.exitCode = 1; });
