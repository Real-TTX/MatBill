// Renders the PNG icons of the web app manifest and the home screen from the SVGs in wwwroot (no image library needed: Playwright's headless shell draws them).
//   NODE_PATH=tests/e2e/node_modules node tools/icons.js     (playwright-core and its headless shell)
const path = require('path');
const fs = require('fs');
const { chromium } = require('playwright-core'); // tests/e2e has it (npm install there), or NODE_PATH

const web = path.join(__dirname, '..', 'src', 'MatBill', 'wwwroot');
const jobs = [
  // [source, target, size]: the tile of logo.svg keeps its round corners, the maskable icon is the full square (the system cuts its own shape)
  ['logo.svg', 'img/icon-192.png', 192],
  ['logo.svg', 'img/icon-512.png', 512],
  // small sizes take the plain receipt (favicon.svg): the details of the large logo turn into noise below 32 px
  ['favicon.svg', 'img/favicon-32.png', 32],
  ['img/icon-maskable.svg', 'img/icon-maskable-192.png', 192],
  ['img/icon-maskable.svg', 'img/icon-maskable-512.png', 512],
  // iOS rounds the corners itself and shows transparency as black: the full square.
  ['img/icon-maskable.svg', 'img/apple-touch-icon.png', 180],
];

(async () => {
  const browser = await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  const page = await browser.newPage();
  for (const [source, target, size] of jobs) {
    const svg = fs.readFileSync(path.join(web, source), 'utf8');
    await page.setViewportSize({ width: size, height: size });
    await page.setContent(`<html><body style="margin:0;background:transparent">${svg.replace('<svg ', `<svg width="${size}" height="${size}" `)}</body></html>`);
    await page.screenshot({ path: path.join(web, target), omitBackground: true, clip: { x: 0, y: 0, width: size, height: size } });
    console.log('wrote', target);
  }
  await browser.close();
})();

// On Windows, Playwright's own headless shell instead of Edge/Chrome: at start-up Edge checks whether the
// Windows account has a blank password by signing in without one, and that counts as a failed logon.
// Playwright gives every launch a fresh profile, so every run costs one, and ten lock the account.
// Elsewhere (CI on Linux) the channel stays as it was; on Windows without a headless shell it stops.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
