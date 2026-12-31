// Takes the website's pictures from the demo: npm run pictures (add names, such as "-- services cost", for only those).
// It starts a fresh copy of the demo, so nothing you changed in another one shows up. Needs Google Chrome.
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { chromium } from 'playwright-core';

const project = resolve(import.meta.dirname, '..');
const out = resolve(process.env.OUT ?? resolve(project, '../../docs/img'));
const base = 'http://127.0.0.1:5198/';
const zoomOut = '[title*="out" i]';

// path: the page. shows: text that proves its data has loaded. click: what to open first. from: what the picture starts at (otherwise the top of the page).
const pages = [
  { name: 'findings', path: 'findings', shows: 'made things worse', click: ['text=made things worse'], from: '.od-main .od-chip' },
  { name: 'services', path: 'services', shows: 'Thicker lines', click: [zoomOut, zoomOut, zoomOut, zoomOut] },
  { name: 'kubernetes', path: 'kubernetes', shows: 'is crash looping', from: 'nav.od-tabs' },
  { name: 'issues', path: 'issues', shows: 'SqlException' },
  { name: 'timeline', path: 'timeline', shows: 'First sign of trouble', from: 'text=First sign of trouble' },
  { name: 'releases', path: 'releases', shows: 'What runs where', from: 'h2:has-text("What runs where")' },
  { name: 'cost', path: 'environments', click: ['[role=tab]:has-text("Cost")'], from: 'text=cost is up' },
  { name: 'digest', path: 'digest', shows: 'payments-api is failing' },
  { name: 'status', path: 'azure/status', shows: 'Planned maintenance: Azure SQL' },
  { name: 'expiry', path: 'expiry', shows: 'deploy-pipeline' },
  { name: 'queues', path: 'messaging', shows: 'payment-retries' },
  { name: 'signals', path: 'signals', shows: 'shop-sql/orders-db', from: 'h2:has-text("Rules")' },
];
// Taken last, after the menu has been rearranged. whole: include the menu and top bar.
const arranged = [
  { name: 'menu', path: 'plugins', click: ['text=Arrange the menu'], whole: true },
  { name: 'parts', path: 'plugins', shows: 'Choose parts', click: ['.od-parts summary'], from: '.od-plugin:has(.od-parts)' },
];

const only = process.argv.slice(2);
const wanted = list => list.filter(p => !only.length || only.includes(p.name));
const unknown = only.filter(n => ![...pages, ...arranged].some(p => p.name === n));
if (unknown.length) { console.error(`No picture called ${unknown.join(', ')}.`); process.exit(1); }

const built = spawnSync('dotnet', ['build', project, '-v', 'q', '--nologo'], { encoding: 'utf8' });
if (built.status !== 0) { console.error(built.stdout, built.stderr); process.exit(1); }

const demo = spawn('dotnet', [resolve(project, 'bin/Debug/net10.0/OpsDashboard.Demo.dll'), '--port', '5198'], { cwd: project, stdio: ['ignore', 'pipe', 'inherit'] });
let browser, failed = 0;
try {
  await new Promise((ok, no) => {
    const timer = setTimeout(() => no(new Error('The demo did not get ready within a minute.')), 60000);
    demo.stdout.on('data', d => { if (`${d}`.includes('Demo ready')) { clearTimeout(timer); ok(); } });
    demo.on('error', no);
    demo.on('exit', code => no(new Error(`The demo stopped (${code}). Is port 5198 in use?`)));
  });
  mkdirSync(out, { recursive: true });
  browser = await chromium.launch({ channel: 'chrome' });
  await takeAll(wanted(pages));
  if (wanted(arranged).length) { await arrangeMenu(); await takeAll(wanted(arranged)); }
} catch (e) {
  console.error(e.message); failed++;
} finally {
  await browser?.close();
  demo.removeAllListeners('exit'); demo.kill();
}
process.exit(failed ? 1 : 0);

async function takeAll(list) {
  // One theme after the other: two windows on the same page share its data, and only the one that loads it is told when it's there.
  const jobs = [...list];
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (jobs.length) { const page = jobs.shift(); await take(page, 'light'); await take(page, 'dark'); }
  }));
}

async function open(path, options) {
  const page = await (await browser.newContext(options)).newPage();
  page.setDefaultTimeout(10000);
  await page.goto(base + path);
  await page.waitForSelector('.od-nav a');
  await page.waitForTimeout(3000); // let the page load and settle
  return page;
}

async function take({ name, path, shows, click = [], from, whole }, theme) {
  // Every picture is 1680 x 1200 pixels: the content alone at twice its size, or the whole window a little smaller.
  const width = whole ? 1090 : 840, height = width * 1200 / 1680;
  let page;
  try {
    page = await open(path, { viewport: { width: 1090, height: 1500 }, deviceScaleFactor: 1680 / width, colorScheme: theme });
    if (shows) await page.locator('.od-main').getByText(shows).first().waitFor();
    for (const what of click) { await page.locator(what).first().click(); await page.waitForTimeout(500); }
    await page.mouse.move(0, 0);
    await page.evaluate(() => document.activeElement?.blur());
    await page.waitForTimeout(200);
    const main = await page.locator('.od-main').boundingBox();
    const start = from && await page.locator(from).first().boundingBox();
    const clip = whole ? { x: 0, y: 0, width, height } : { x: main.x + 1, y: start ? start.y - 18 : main.y, width, height };
    const png = (await page.screenshot({ clip })).toString('base64');
    const webp = await page.evaluate(async data => {
      const image = new Image(); image.src = data; await image.decode();
      const canvas = Object.assign(document.createElement('canvas'), { width: 1680, height: 1200 });
      canvas.getContext('2d').drawImage(image, 0, 0, 1680, 1200);
      return canvas.toDataURL('image/webp', .86).split(',')[1];
    }, 'data:image/png;base64,' + png);
    const bytes = Buffer.from(webp, 'base64');
    writeFileSync(resolve(out, `${name}-${theme}.webp`), bytes);
    console.log(`${name}-${theme}.webp ${Math.round(bytes.length / 1024)} KB`);
  } catch (e) {
    failed++; console.error(`${name} ${theme} failed: ${e.message.split('\n')[0]}`);
  } finally { await page?.context().close(); }
}

/** Unticks Azure's message queues and puts a group called "Every day" at the top of the menu. */
async function arrangeMenu() {
  const page = await open('plugins', { viewport: { width: 1360, height: 1200 } });
  const pause = () => page.waitForTimeout(300);
  await page.locator('.od-parts summary').first().click();
  await page.locator('.od-parts label:has-text("Message queues") input').first().uncheck(); await pause();
  await page.click('text=Arrange the menu'); await pause();
  await page.fill('[aria-label="New group name"]', 'Every day');
  await page.click('text=Add group'); await pause();
  for (const name of ['Services', 'Kubernetes', 'Live logs']) { await page.selectOption(`select[aria-label="Group for ${name}"]`, 'Every day'); await pause(); }
  const up = page.locator('[title="Move Every day up"]');
  for (let i = 0; i < 20 && !await up.evaluate(e => e.disabled || e.hasAttribute('disabled')); i++) { await up.click(); await pause(); }
  await page.context().close();
}
