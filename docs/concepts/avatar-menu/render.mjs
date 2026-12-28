import { chromium } from 'playwright';
import http from 'node:http'; import fs from 'node:fs'; import path from 'node:path';
const root = process.cwd();
const types = { '.html':'text/html', '.js':'text/javascript', '.otf':'font/otf', '.png':'image/png' };
const server = http.createServer((q, r) => { const p = path.join(root, decodeURIComponent(q.url.split('?')[0])); if (!fs.existsSync(p)) { r.writeHead(404); return r.end(); } r.writeHead(200, { 'content-type': types[path.extname(p)] || 'application/octet-stream' }); fs.createReadStream(p).pipe(r); }).listen(8765);
const [mode, ...rest] = process.argv.slice(2);
const browser = await chromium.launch({ args: ['--use-angle=swiftshader', '--enable-unsafe-swiftshader', '--ignore-gpu-blocklist'] });
const page = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
page.on('console', m => console.log('console:', m.text())); page.on('pageerror', e => console.log('pageerror:', e.message));
const theme = process.env.UI || 'frost';
await page.goto('http://localhost:8765/index.html?theme=mist&ui=' + theme); await page.evaluate(() => window.ready);
if (mode === 'stills') {
  fs.mkdirSync('stills', { recursive: true });
  for (const t of rest) { await page.evaluate(t => window.renderAt(+t), t); await page.screenshot({ path: `stills/${theme}-t${t}.png` }); }
} else {
  const fps = 30; const dur = await page.evaluate(() => window.DURATION); fs.rmSync('frames', { recursive: true, force: true }); fs.mkdirSync('frames', { recursive: true });
  for (let i = 0; i < Math.round(dur * fps); i++) { await page.evaluate(t => window.renderAt(t), i / fps); await page.screenshot({ path: `frames/f${String(i).padStart(5, '0')}.jpg`, type: 'jpeg', quality: 92 }); if (i % 60 === 0) console.log('frame', i); }
}
await browser.close(); server.close();
