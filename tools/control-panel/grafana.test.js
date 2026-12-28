'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const http = require('node:http');

const { buildPageContentSecurityPolicy, loadGrafanaConfig } = require('./grafana');
const { createControlPanelServer } = require('./server');

test('loadGrafanaConfig is disabled when the URL is unset and ignores the retired dashboard list', () => {
  assert.deepEqual(loadGrafanaConfig({}), { enabled: false, origin: null });
  assert.deepEqual(loadGrafanaConfig({ CP_GRAFANA_URL: '  ' }), { enabled: false, origin: null });
  assert.deepEqual(loadGrafanaConfig({ CP_GRAFANA_DASHBOARDS: 'not json' }), { enabled: false, origin: null });
  assert.deepEqual(
    loadGrafanaConfig({ CP_GRAFANA_URL: 'https://grafana.example.invalid', CP_GRAFANA_DASHBOARDS: 'not json' }),
    { enabled: true, origin: 'https://grafana.example.invalid' }
  );
});

test('loadGrafanaConfig accepts an https origin on a different host', () => {
  const config = loadGrafanaConfig(
    { CP_GRAFANA_URL: 'https://grafana.example.invalid/' },
    { publicHost: 'panel.example.invalid' }
  );
  assert.deepEqual(config, { enabled: true, origin: 'https://grafana.example.invalid' });
});

test('loadGrafanaConfig rejects unsafe origins and the panel host itself', () => {
  const load = (url) => () => loadGrafanaConfig({ CP_GRAFANA_URL: url }, { publicHost: 'panel.example.invalid' });
  for (const url of [
    'http://grafana.example.invalid',
    'grafana.example.invalid',
    'https://user:pw@grafana.example.invalid',
    'https://grafana.example.invalid/grafana',
    'https://grafana.example.invalid/?orgId=1',
    'https://grafana.example.invalid/#x',
    'javascript:alert(1)',
    'https://panel.example.invalid',
    'https://PANEL.example.invalid/',
  ]) {
    assert.throws(load(url), /CP_GRAFANA_URL/, url);
  }
});

test('page CSP allows framing only the Grafana origin, and nothing when Grafana is not configured', () => {
  assert.equal(buildPageContentSecurityPolicy({ enabled: false, origin: null }), "frame-ancestors 'none'; frame-src 'none'");
  assert.equal(buildPageContentSecurityPolicy(undefined), "frame-ancestors 'none'; frame-src 'none'");
  assert.equal(
    buildPageContentSecurityPolicy({ enabled: true, origin: 'https://grafana.example.invalid' }),
    "frame-ancestors 'none'; frame-src https://grafana.example.invalid"
  );
});

function get(port, pathname) {
  return new Promise((resolve, reject) => {
    http.get({ host: '127.0.0.1', port, path: pathname }, (r) => {
      const chunks = [];
      r.on('data', (c) => chunks.push(c));
      r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body: Buffer.concat(chunks).toString('utf8') }));
    }).on('error', reject);
  });
}

test('server exposes the Grafana settings to the page and requires authorization for them', async () => {
  const stub = { getState: () => ({}), getSnapshot: () => ({}) };
  let authorized = true;
  const { server } = createControlPanelServer({
    verifier: {
      authorizeRequest: async () => (authorized
        ? { ok: true, email: 'user@example.com' }
        : { ok: false, statusCode: 401, code: 'MISSING_JWT', error: 'missing' }),
    },
    k3s: stub,
    workloads: {},
    zones: stub,
    dataExec: {},
    emitOperationLog: () => {},
    grafana: loadGrafanaConfig(
      { CP_GRAFANA_URL: 'https://grafana.example.invalid' },
      { publicHost: 'panel.example.invalid' }
    ),
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  try {
    const page = await get(port, '/');
    assert.equal(page.headers['content-security-policy'], "frame-ancestors 'none'; frame-src https://grafana.example.invalid");
    assert.match(page.body, /id="grafana-frame"/);

    const settings = JSON.parse((await get(port, '/api/grafana')).body);
    assert.equal(settings.enabled, true);
    assert.equal(settings.origin, 'https://grafana.example.invalid');
    assert.equal('dashboards' in settings, false);

    authorized = false;
    assert.equal((await get(port, '/api/grafana')).status, 401);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});
