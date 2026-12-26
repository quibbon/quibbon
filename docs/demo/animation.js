'use strict';
// Draws animation.html picture by picture into a folder. gif.py makes the GIF of them:
//   node docs/demo/animation.js FOLDER && python docs/demo/gif.py FOLDER docs/images/how-it-works.gif
const path = require('path'), fs = require('fs'), { execSync } = require('child_process'), { pathToFileURL } = require('url');
const { chromium } = require(path.join(execSync('npm root -g').toString().trim(), 'playwright'));
const folder = process.argv[2], perSecond = 12.5;
if (!folder) throw new Error('Name a folder for the pictures.');

(async () => {
  fs.mkdirSync(folder, { recursive: true });
  const browser = await chromium.launch(), together = 4;
  await Promise.all(Array.from({ length: together }, async (_, first) => {
    const page = await browser.newPage({ viewport: { width: 1200, height: 675 } });
    await page.goto(`${pathToFileURL(path.join(__dirname, 'animation.html'))}#still`);
    await page.waitForLoadState('load');
    const all = Math.round(await page.evaluate('LENGTH') * perSecond);
    for (let i = first; i < all; i += together) {
      await page.evaluate(t => draw(t), i / perSecond);
      await page.screenshot({ path: path.join(folder, `${String(i).padStart(4, '0')}.png`) });
    }
  }));
  await browser.close();
})();
