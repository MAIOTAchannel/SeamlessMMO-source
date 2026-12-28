import { chromium } from 'playwright';
import http from 'node:http'; import fs from 'node:fs'; import path from 'node:path';
const types = { '.html':'text/html', '.js':'text/javascript', '.otf':'font/otf', '.png':'image/png' };
const server = http.createServer((q, r) => { const p = path.join(process.cwd(), decodeURIComponent(q.url.split('?')[0])); if (!fs.existsSync(p)) { r.writeHead(404); return r.end(); } r.writeHead(200, { 'content-type': types[path.extname(p)] || 'application/octet-stream' }); fs.createReadStream(p).pipe(r); }).listen(8766);
const b = await chromium.launch({ args: ['--use-angle=swiftshader', '--enable-unsafe-swiftshader', '--ignore-gpu-blocklist'] });
const pg = await b.newPage({ viewport: { width: 1920, height: 1080 } });
pg.on('pageerror', e => console.log('pageerror:', e.message)); pg.on('console', m => console.log('console:', m.text()));
await pg.goto('http://localhost:8766/' + process.argv[2]); await pg.waitForFunction(() => window.done, null, { timeout: 120000 }); await pg.waitForTimeout(300);
await pg.screenshot({ path: process.argv[3] }); await b.close(); server.close();
