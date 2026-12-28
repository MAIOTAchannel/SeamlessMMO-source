'use strict';

const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const test = require('node:test');

const { createAccessVerifier, loadAccessConfig } = require('./access');
const { createOperationLogger } = require('./operation-log');
const { createControlPanelServer, startFromEnv } = require('./server');
const { createWorkloadsService } = require('./workloads');
const { createDataExecService } = require('./data-exec');

function createTestJwtHelper() {
  const { publicKey, privateKey } = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  const jwk = publicKey.export({ format: 'jwk' });
  jwk.kid = 'k1';
  jwk.use = 'sig';
  jwk.alg = 'RS256';
  const config = loadAccessConfig({
    CP_CF_ACCESS_TEAM_DOMAIN: 'team.cloudflareaccess.com',
    CP_CF_ACCESS_AUD: 'aud-1',
    CP_PUBLIC_HOST: 'panel.example.com',
    CP_CF_ACCESS_ALLOWED_EMAILS: 'operator@example.com',
  });
  const verifier = createAccessVerifier(config, {
    fetchJwks: async () => ({ keys: [jwk] }),
  });
  const sign = () => {
    const now = Math.floor(Date.now() / 1000);
    const h = Buffer.from(JSON.stringify({ alg: 'RS256', kid: 'k1', typ: 'JWT' })).toString('base64url');
    const p = Buffer.from(JSON.stringify({ iss: config.issuer, aud: [config.aud], exp: now + 300, email: 'operator@example.com' })).toString('base64url');
    const s = crypto.sign('sha256', Buffer.from(`${h}.${p}`), privateKey).toString('base64url');
    return `${h}.${p}.${s}`;
  };
  return { verifier, sign };
}

function httpRequest(port, method, pathname, headers = {}, bodyObj = undefined) {
  return new Promise((resolve, reject) => {
    const bodyText = bodyObj === undefined ? null : JSON.stringify(bodyObj);
    const req = http.request(
      {
        host: '127.0.0.1',
        port,
        path: pathname,
        method,
        headers: bodyText === null
          ? headers
          : { 'content-type': 'application/json', 'content-length': Buffer.byteLength(bodyText), ...headers },
      },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
        res.on('end', () => {
          resolve({ status: res.statusCode, body: Buffer.concat(chunks).toString('utf8') });
        });
      }
    );
    req.on('error', reject);
    if (bodyText !== null) req.write(bodyText);
    req.end();
  });
}

test('startFromEnv fails when Access configuration is missing', () => {
  assert.throws(() => startFromEnv({}), /CP_CF_ACCESS_TEAM_DOMAIN/);
});

test('server enforces Access JWT on all routes except /healthz and logs operations without secrets/values', async () => {
  const { verifier, sign } = createTestJwtHelper();
  const loggedLines = [];
  const emitOperationLog = createOperationLogger((line) => loggedLines.push(line));

  const runKubectl = async (args) => {
    if (args[0] === 'exec' && args.includes('deploy/redis')) return { code: 0, stdout: 'OK\n', stderr: '' };
    if (args[0] === 'exec' && args.includes('progress-postgres-0')) return { code: 0, stdout: 'ok', stderr: '' };
    return { code: 0, stdout: 'ok', stderr: '' };
  };

  const { server } = createControlPanelServer({
    verifier,
    k3s: {
      getState: () => ({ status: 'ok', stale: false, lastSuccessAt: '2026-11-17T00:00:00Z', workloads: [], pods: [], events: [] }),
      pollOnce: async () => ({ ok: true }),
      streamPodLogs: () => ({ kill() {} }),
    },
    workloads: createWorkloadsService({ runKubectl }),
    zones: {
      getSnapshot: () => ({ zoneManager: { status: 'ok' }, i3: { status: 'ok' }, zones: [] }),
      refreshAll: async () => ({}),
      setDrain: async () => ({ ok: true }),
      controlZone: async () => ({ ok: true }),
      streamZoneLogs: () => ({ kill() {} }),
    },
    dataExec: createDataExecService({ runKubectl }),
    emitOperationLog,
    sseKeepaliveMs: 30,
  });

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();

  try {
    // 1. /healthz allowed without JWT
    const healthRes = await httpRequest(port, 'GET', '/healthz');
    assert.equal(healthRes.status, 200);

    // 2. API without JWT rejected (401)
    const unauthRes = await httpRequest(port, 'GET', '/api/state', { host: 'panel.example.com' });
    assert.equal(unauthRes.status, 401);

    // 3. Valid JWT succeeds and operation log omits values/SQL/secrets
    const jwt = sign();
    const scaleRes = await httpRequest(
      port,
      'POST',
      '/api/workloads/scale',
      {
        host: 'panel.example.com',
        origin: 'https://panel.example.com',
        'cf-access-jwt-assertion': jwt,
      },
      { kind: 'deploy', name: 'gateway', replicas: 2 }
    );
    assert.equal(scaleRes.status, 200);

    const sqlRawRes = await httpRequest(
      port,
      'POST',
      '/api/data/sql/raw',
      {
        host: 'panel.example.com',
        origin: 'https://panel.example.com',
        'cf-access-jwt-assertion': jwt,
      },
      { sql: 'UPDATE t SET secret_col = \'super-secret-value\'', confirmName: 'progress' }
    );
    assert.equal(sqlRawRes.status, 200);

    assert.equal(loggedLines.length, 2);
    const log1 = JSON.parse(loggedLines[0]);
    assert.equal(log1.actor, 'operator@example.com');
    assert.equal(log1.action, 'workload.scale');
    assert.equal(log1.target, 'deploy/gateway');
    assert.equal(log1.result, 'ok');

    const log2Text = loggedLines[1];
    assert.equal(log2Text.includes('super-secret-value'), false);
    assert.equal(log2Text.includes('UPDATE'), false);

    // 4. SSE sends keepalive comment line
    const sseText = await new Promise((resolve, reject) => {
      const req = http.get(
        `http://127.0.0.1:${port}/api/events`,
        { headers: { host: 'panel.example.com', 'cf-access-jwt-assertion': jwt } },
        (res) => {
          let buf = '';
          res.on('data', (chunk) => {
            buf += chunk.toString('utf8');
            if (buf.includes(': keepalive')) {
              req.destroy();
              resolve(buf);
            }
          });
        }
      );
      req.on('error', reject);
    });
    assert.match(sseText, /: keepalive\n\n/);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});

test('public/index.html does not interpolate values into innerHTML, insertAdjacentHTML, or document.write', () => {
  const html = fs.readFileSync(path.join(__dirname, 'public', 'index.html'), 'utf8');
  assert.doesNotMatch(html, /innerHTML\s*=[\s\S]{0,120}\$\{/);
  assert.doesNotMatch(html, /insertAdjacentHTML/);
  assert.doesNotMatch(html, /document\.write/);
});

test('page response forbids framing and shows CPU as percent instead of raw millicores', async () => {
  const stub = { getState: () => ({}), getSnapshot: () => ({}) };
  const { server } = createControlPanelServer({
    verifier: { authorizeRequest: async () => ({ ok: true, email: 'user@example.com' }) },
    k3s: stub,
    workloads: {},
    zones: stub,
    dataExec: {},
    emitOperationLog: () => {},
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  try {
    const res = await new Promise((resolve, reject) => {
      http.get({ host: '127.0.0.1', port: server.address().port, path: '/' }, (r) => {
        const chunks = [];
        r.on('data', (c) => chunks.push(c));
        r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body: Buffer.concat(chunks).toString('utf8') }));
      }).on('error', reject);
    });
    assert.equal(res.status, 200);
    assert.equal(res.headers['content-security-policy'], "frame-ancestors 'none'; frame-src 'none'");
    assert.equal(res.headers['x-frame-options'], 'DENY');
    assert.match(res.body, /p\.cpuPercent\.toFixed\(1\)\}%/);
    assert.doesNotMatch(res.body, /appendTextCell\(tr, p\.cpu \?\?/);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});

test('page labels operations in Japanese and shows ZoneServer CPU, memory and start time', () => {
  const html = require('node:fs').readFileSync(require('node:path').join(__dirname, 'public', 'index.html'), 'utf8');
  for (const english of ["['Start',", "['Stop',", "['Restart',", "['Drain',", "['Undrain',", 'Rollout Restart', 'Scale (0..']) {
    assert.equal(html.includes(english), false, `English label remains: ${english}`);
  }
  for (const japanese of ['新規受付を止める', '新規受付を再開', "['起動',", "['停止',", "['再起動',", '台数を変更', '再起動（順次入替）']) {
    assert.equal(html.includes(japanese), true, `Japanese label missing: ${japanese}`);
  }
  assert.match(html, /z\.cpuPercent\.toFixed\(1\)\}%/);
  assert.match(html, /formatBytes\(z\.memoryBytes\)/);
  assert.match(html, /z\.startedAt/);
});
