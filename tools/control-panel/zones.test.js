'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const { HttpInputError } = require('./http-security');
const { createZonesService, normalizeZmZones, reconcileZones } = require('./zones');

test('normalizeZmZones parses actual ZoneManager /api/zones shape and computes drainingSummary', () => {
  const zones = normalizeZmZones({
    zones: [
      {
        zoneName: 'StarterTown',
        serverCount: 1,
        playerCount: 2,
        servers: [{ zoneId: '11111111-1111-1111-1111-111111111111', zoneName: 'StarterTown', ip: '192.168.0.50', port: 10000, playerCount: 2, draining: true }],
      },
      {
        zoneName: 'StarterTownWest',
        serverCount: 2,
        playerCount: 5,
        servers: [
          { zoneId: '22222222-2222-2222-2222-222222222222', zoneName: 'StarterTownWest', ip: '192.168.0.50', port: 10001, playerCount: 3, draining: true },
          { zoneId: '33333333-3333-3333-3333-333333333333', zoneName: 'StarterTownWest', ip: '192.168.0.50', port: 10011, draining: false },
        ],
      },
    ],
  });

  assert.equal(zones[0].drainingSummary, 'all');
  assert.equal(zones[0].servers[0].zoneId, '11111111-1111-1111-1111-111111111111');
  assert.equal(zones[1].drainingSummary, 'partial');
  assert.equal(zones[1].servers[1].playerCount, null);
});

test('reconcileZones expects /home/maiota/seamless/zone-launch and distinguishes discrepancies', () => {
  const zmState = {
    status: 'ok',
    zones: [
      { name: 'StarterTown', serverCount: 1, playerCount: 2, drainingSummary: 'none', servers: [{ zoneId: 'id-1', draining: false }] },
      { name: 'StarterTownEast', serverCount: 1, playerCount: 0, drainingSummary: 'none', servers: [{ zoneId: 'id-2', draining: false }] },
      { name: 'StarterTownWest', serverCount: 1, playerCount: 1, drainingSummary: 'none', servers: [{ zoneId: 'id-3', draining: false }] },
    ],
  };
  const i3State = {
    status: 'ok',
    zones: [
      { name: 'StarterTown', activeState: 'active', subState: 'running', pid: 100, execPath: '/home/maiota/seamless/zone-launch' },
      { name: 'StarterTownEast', activeState: 'inactive', subState: 'dead', pid: null, execPath: '/home/maiota/seamless/zone-launch' },
      { name: 'StarterTownWest', activeState: 'active', subState: 'running', pid: 102, execPath: '/home/maiota/.seamless-west-stage-1/ZoneServer.x86_64' },
      { name: 'StarterTownSouth', activeState: 'active', subState: 'running', pid: 103, execPath: '/home/maiota/seamless/zone-launch' },
    ],
  };

  const rows = Object.fromEntries(reconcileZones(zmState, i3State).map((r) => [r.name, r]));
  assert.equal(rows.StarterTown.discrepancy, 'ok');
  assert.equal(rows.StarterTownEast.discrepancy, 'registered_unit_stopped');
  assert.equal(rows.StarterTownWest.discrepancy, 'unexpected_exec_path');
  assert.equal(rows.StarterTownSouth.discrepancy, 'unit_running_unregistered');
});

test('setDrain sends GUID to ZoneManager, rejects unknown zoneId with 404, preserves 409, and refreshAll prevents overlap', async () => {
  const httpCalls = [];
  let releaseRefresh;
  const refreshGate = new Promise((resolve) => {
    releaseRefresh = resolve;
  });
  let gateFirstGet = true;
  let drainResponseStatus = 200;

  const guid = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';
  const svc = createZonesService({
    zmUrl: 'http://zonemanager.example.invalid:7060',
    sshHost: '192.0.2.50',
    sshUser: 'maiota',
    sshKeyPath: '/etc/panel-ssh/id_ed25519',
    sshKnownHostsPath: '/etc/panel-ssh/known_hosts',
    httpRequestFn: async (url, opts) => {
      httpCalls.push([opts.method, url]);
      if (opts.method === 'GET') {
        if (gateFirstGet) {
          gateFirstGet = false;
          await refreshGate;
        }
        return {
          statusCode: 200,
          body: JSON.stringify({
            zones: [{
              zoneName: 'StarterTown',
              serverCount: 1,
              playerCount: 3,
              servers: [{ zoneId: guid, zoneName: 'StarterTown', ip: '192.0.2.50', port: 10000, playerCount: 3, draining: false }],
            }],
          }),
        };
      }
      return { statusCode: drainResponseStatus, body: '{}' };
    },
    execFileFn: async () => ({
      code: 0,
      stdout: JSON.stringify({ zones: [{ name: 'StarterTown', activeState: 'active', subState: 'running', pid: 101, execPath: '/home/maiota/seamless/zone-launch' }] }),
      stderr: '',
    }),
  });

  // Concurrent refreshAll is skipped while in flight
  const p1 = svc.refreshAll();
  const p2 = await svc.refreshAll();
  assert.equal(p2.skipped, true);
  assert.equal(p2.reason, 'in_flight');
  releaseRefresh();
  const r1 = await p1;
  assert.equal(r1.skipped, false);

  // Unknown zoneId -> 404 without calling POST
  await assert.rejects(
    () => svc.setDrain('00000000-0000-0000-0000-000000000000', true),
    (e) => e instanceof HttpInputError && e.statusCode === 404
  );

  // Known zoneId -> POST /api/zones/<guid>/drain
  const drainRes = await svc.setDrain(guid, true);
  assert.equal(drainRes.zoneId, guid);
  assert.equal(drainRes.zoneName, 'StarterTown');
  assert.equal(httpCalls.some(([m, u]) => m === 'POST' && u.endsWith(`/api/zones/${guid}/drain`)), true);

  // ZoneManager 409 Stale is preserved as 409
  drainResponseStatus = 409;
  await assert.rejects(
    () => svc.setDrain(guid, false),
    (e) => e instanceof HttpInputError && e.statusCode === 409
  );
});

test('zones service passes -p <port> (default 22 or CP_I3_SSH_PORT) and fails with 503 without calling ssh on invalid port', async () => {
  const mkService = (sshPort, sshCalls) => createZonesService({
    zmUrl: 'http://zonemanager.example.invalid:7060',
    sshHost: '192.0.2.50',
    sshPort,
    sshUser: 'maiota',
    sshKeyPath: '/etc/panel-ssh/id_ed25519',
    sshKnownHostsPath: '/etc/panel-ssh/known_hosts',
    httpRequestFn: async () => ({ statusCode: 200, body: JSON.stringify({ zones: [] }) }),
    execFileFn: async (cmd, args) => {
      sshCalls.push([cmd, args]);
      return { code: 0, stdout: JSON.stringify({ zones: [] }), stderr: '' };
    },
  });

  // 1. Default port 22
  const defaultCalls = [];
  const defaultSvc = mkService(undefined, defaultCalls);
  await defaultSvc.refreshI3Status();
  assert.equal(defaultCalls.length, 1);
  assert.deepEqual(defaultCalls[0][1].slice(0, 2), ['-p', '22']);

  // 2. Custom port 10000
  const customCalls = [];
  const customSvc = mkService('10000', customCalls);
  await customSvc.controlZone({ zone: 'StarterTown', action: 'start' });
  assert.equal(customCalls.length, 2);
  assert.deepEqual(customCalls[0][1].slice(0, 2), ['-p', '10000']);
  assert.deepEqual(customCalls[1][1].slice(0, 2), ['-p', '10000']);

  // 3. Invalid ports return 503 and never spawn ssh
  for (const badPort of ['0', '65536', 'abc', '10 000']) {
    const badCalls = [];
    const badSvc = mkService(badPort, badCalls);
    await assert.rejects(
      () => badSvc.controlZone({ zone: 'StarterTown', action: 'start' }),
      (e) => e instanceof HttpInputError && e.statusCode === 503
    );
    const i3Res = await badSvc.refreshI3Status();
    assert.equal(i3Res.status, 'error');
    assert.equal(badCalls.length, 0, `ssh must not be called for invalid port "${badPort}"`);
  }
});

test('computeZoneCpuPercent derives percent of one core from cumulative CPU time and never invents 0', () => {
  const { computeZoneCpuPercent } = require('./zones');
  const sample = (pid, cpuUsageNSec) => ({ pid, cpuUsageNSec });
  // 1.2 秒分の CPU 時間を 15 秒で使った → 8%
  assert.equal(computeZoneCpuPercent(sample(10, 1_000_000_000), sample(10, 2_200_000_000), 15_000), 8);
  // 2 コア分使い続けた → 200%
  assert.equal(computeZoneCpuPercent(sample(10, 0), sample(10, 30_000_000_000), 15_000), 200);
  assert.equal(computeZoneCpuPercent(sample(10, 5), sample(10, 5), 15_000), 0);
  // 前回なし、プロセス入替、巻き戻り、間隔なし、値なしは null
  assert.equal(computeZoneCpuPercent(undefined, sample(10, 5), 15_000), null);
  assert.equal(computeZoneCpuPercent(sample(10, 5), sample(11, 9), 15_000), null);
  assert.equal(computeZoneCpuPercent(sample(10, 9), sample(10, 5), 15_000), null);
  assert.equal(computeZoneCpuPercent(sample(10, 5), sample(10, 9), 0), null);
  assert.equal(computeZoneCpuPercent(sample(null, 5), sample(null, 9), 15_000), null);
  assert.equal(computeZoneCpuPercent(sample(10, null), sample(10, 9), 15_000), null);
});

test('zones service reports CPU percent from the second status sample and passes memory and restarts through', async () => {
  const samples = [
    { name: 'StarterTown', activeState: 'active', subState: 'running', pid: 100, execPath: '/home/maiota/seamless/zone-launch', cpuUsageNSec: 10_000_000_000, memoryBytes: 344092672, restarts: 0 },
    { name: 'StarterTown', activeState: 'active', subState: 'running', pid: 100, execPath: '/home/maiota/seamless/zone-launch', cpuUsageNSec: 11_500_000_000, memoryBytes: 350000000, restarts: 0 },
    { name: 'StarterTown', activeState: 'active', subState: 'running', pid: 200, execPath: '/home/maiota/seamless/zone-launch', cpuUsageNSec: 100_000_000, memoryBytes: 120000000, restarts: 1 },
    { name: 'StarterTown', activeState: 'inactive', subState: 'dead', pid: null, execPath: '/home/maiota/seamless/zone-launch', cpuUsageNSec: null, memoryBytes: null, restarts: 1 },
  ];
  let call = 0;
  let clockMs = 0;
  const service = createZonesService({
    zmUrl: 'http://zonemanager.example.invalid:7060',
    sshHost: '192.0.2.50',
    sshUser: 'maiota',
    sshKeyPath: '/etc/panel-ssh/id_ed25519',
    sshKnownHostsPath: '/etc/panel-ssh/known_hosts',
    monotonicNowMs: () => clockMs,
    httpRequestFn: async () => ({ statusCode: 200, body: JSON.stringify({ zones: [] }) }),
    execFileFn: async () => ({ code: 0, stdout: JSON.stringify({ zones: [samples[call++]] }), stderr: '' }),
  });
  const row = async () => {
    await service.refreshAll();
    return service.getSnapshot().zones.find((z) => z.name === 'StarterTown');
  };

  const first = await row();
  assert.equal(first.cpuPercent, null);
  assert.equal(first.memoryBytes, 344092672);
  assert.equal(first.restarts, 0);

  clockMs = 15_000;
  assert.equal((await row()).cpuPercent, 10);

  clockMs = 30_000;
  const restarted = await row();
  assert.equal(restarted.cpuPercent, null);
  assert.equal(restarted.restarts, 1);

  clockMs = 45_000;
  const stopped = await row();
  assert.equal(stopped.cpuPercent, null);
  assert.equal(stopped.memoryBytes, null);
});
