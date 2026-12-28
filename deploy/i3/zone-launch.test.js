'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const test = require('node:test');

const ZONE_LAUNCH_PATH = path.join(__dirname, 'zone-launch');

function resolveBash() {
  if (process.platform === 'win32') {
    const gitBash = 'C:\\Program Files\\Git\\bin\\bash.exe';
    if (fs.existsSync(gitBash)) return gitBash;
  }
  return 'bash';
}

function toBashPath(p) {
  return p.replace(/\\/g, '/');
}

function setupFixture({ curlExitCode = 0 } = {}) {
  const baseDir = fs.mkdtempSync(path.join(os.tmpdir(), 'zone-launch-test-'));
  const zonesDir = path.join(baseDir, 'zones');
  const buildDir = path.join(baseDir, 'zone-builds', 'StarterTownCore');
  const binDir = path.join(baseDir, 'bin');
  fs.mkdirSync(zonesDir, { recursive: true });
  fs.mkdirSync(buildDir, { recursive: true });
  fs.mkdirSync(binDir, { recursive: true });

  fs.writeFileSync(
    path.join(baseDir, 'zone-env.sh'),
    [
      'export ZONEMANAGER_ADDRESS="http://127.0.0.1:17061/"',
      'export ZONE_ADVERTISE_HOST="192.168.0.50"',
      'export ZONE_OUTBOX_LEASE_ADDRESS="http://127.0.0.1:17061/"',
      'export ZONE_OUTBOX_STORAGE_ROOT="/tmp/outbox"',
      'export ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS="16"',
      'export ZONE_OUTBOX_MAX_PENDING_EVENTS="1000"',
      'export ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES="1048576"',
      'export ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS="300"',
      'export ZONE_OUTBOX_MAX_JOURNAL_BYTES="10485760"',
      'export SKILL_CATALOG_PATH="/tmp/skills.json"',
    ].join('\n') + '\n',
    'utf8'
  );

  fs.writeFileSync(
    path.join(baseDir, 'zone-secrets.env'),
    [
      'GATEWAY_SERVER_SECRET=dummy-gw-secret-value',
      'GATEWAY_CONNECTION_KEY=dummy-conn-key-value',
      'ACTIVE_SECRET=dummy-active-secret-value',
      'RECOVERY_SECRET=dummy-recovery-secret-value',
      'ZONE_TRANSFER_HANDOFF_SECRET=dummy-handoff-secret-value',
      'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS=64',
    ].join('\n') + '\n',
    'utf8'
  );

  fs.writeFileSync(
    path.join(zonesDir, 'StarterTown.env'),
    ['ZONE_FOLDER=StarterTownCore', 'ZONE_PORT=10000', 'ZONE_INT_ID=21'].join('\n') + '\n',
    'utf8'
  );

  const curlStub = path.join(binDir, 'curl');
  fs.writeFileSync(
    curlStub,
    ['#!/usr/bin/env bash', `exit ${curlExitCode}`].join('\n') + '\n',
    'utf8'
  );
  fs.chmodSync(curlStub, 0o755);

  const launchedMarker = path.join(baseDir, 'launched.marker');
  const stubBin = path.join(buildDir, 'ZoneServer.x86_64');
  fs.writeFileSync(
    stubBin,
    [
      '#!/usr/bin/env bash',
      `touch "${toBashPath(launchedMarker)}"`,
      'for arg in "$@"; do echo "ARG:$arg"; done',
      'for name in ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL GATEWAY_SERVER_SECRET GATEWAY_CONNECTION_KEY ZONE_TRANSFER_HANDOFF_SECRET ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS ZONEMANAGER_ADDRESS ZONE_ADVERTISE_HOST SKILL_CATALOG_PATH ACTIVE_SECRET RECOVERY_SECRET ZONE_FOLDER ZONE_PORT ZONE_INT_ID; do',
      '  if [[ -v "$name" ]]; then echo "ENV:$name=${!name}"; else echo "UNSET:$name"; fi',
      'done',
    ].join('\n') + '\n',
    'utf8'
  );
  fs.chmodSync(stubBin, 0o755);

  return { baseDir, curlStub, launchedMarker };
}

function runZoneLaunch(args, envOverrides = {}) {
  const bash = resolveBash();
  return execFileSync(bash, [toBashPath(ZONE_LAUNCH_PATH), ...args], {
    encoding: 'utf8',
    env: {
      PATH: process.env.PATH,
      ZONE_LAUNCH_WAIT_MAX_ATTEMPTS: '2',
      ZONE_LAUNCH_WAIT_INTERVAL_SEC: '0',
      ...envOverrides,
    },
  });
}

test('zone-launch rejects invalid zone names and unknown zones', () => {
  const { baseDir, curlStub } = setupFixture();
  try {
    const baseEnv = {
      ZONE_LAUNCH_BASE_DIR: toBashPath(baseDir),
      ZONE_LAUNCH_CURL_BIN: toBashPath(curlStub),
    };
    assert.throws(() => runZoneLaunch([], baseEnv));
    assert.throws(() => runZoneLaunch(['../etc/passwd'], baseEnv));
    assert.throws(() => runZoneLaunch(['StarterTown;id'], baseEnv));
    assert.throws(() => runZoneLaunch(['UnknownZone'], baseEnv));
  } finally {
    fs.rmSync(baseDir, { recursive: true, force: true });
  }
});

test('zone-launch builds exact ZoneServer args, exports only allowlisted env vars, creates outbox dir, and keeps secrets out of args', () => {
  const { baseDir, curlStub } = setupFixture({ curlExitCode: 0 });
  try {
    const out = runZoneLaunch(['StarterTown'], {
      ZONE_LAUNCH_BASE_DIR: toBashPath(baseDir),
      ZONE_LAUNCH_CURL_BIN: toBashPath(curlStub),
    });
    const lines = out.trim().split(/\r?\n/);
    const args = lines.filter((l) => l.startsWith('ARG:')).map((l) => l.slice(4));
    const envs = Object.fromEntries(
      lines
        .filter((l) => l.startsWith('ENV:'))
        .map((l) => {
          const kv = l.slice(4);
          const idx = kv.indexOf('=');
          return [kv.slice(0, idx), kv.slice(idx + 1)];
        })
    );
    const unsetVars = new Set(lines.filter((l) => l.startsWith('UNSET:')).map((l) => l.slice(6)));

    assert.deepEqual(args, [
      '-batchmode',
      '-nographics',
      '-zoneName',
      'StarterTown',
      '-zonePort',
      '10000',
      '-zoneIntId',
      '21',
      '-zoneManagerAddress',
      'http://127.0.0.1:17061/',
      '-zoneAdvertiseHost',
      '192.168.0.50',
      '-logFile',
      '-',
    ]);

    const joinedArgs = args.join(' ');
    for (const secretVal of [
      'dummy-gw-secret-value',
      'dummy-conn-key-value',
      'dummy-active-secret-value',
      'dummy-recovery-secret-value',
      'dummy-handoff-secret-value',
    ]) {
      assert.equal(joinedArgs.includes(secretVal), false);
    }

    assert.equal(envs.ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL, 'dummy-active-secret-value');
    assert.equal(envs.ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL, 'dummy-recovery-secret-value');
    assert.equal(envs.GATEWAY_SERVER_SECRET, 'dummy-gw-secret-value');
    assert.equal(envs.GATEWAY_CONNECTION_KEY, 'dummy-conn-key-value');
    assert.equal(envs.ZONE_TRANSFER_HANDOFF_SECRET, 'dummy-handoff-secret-value');
    assert.equal(envs.ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS, '64');
    assert.equal(envs.ZONEMANAGER_ADDRESS, 'http://127.0.0.1:17061/');
    assert.equal(envs.ZONE_ADVERTISE_HOST, '192.168.0.50');
    assert.equal(envs.SKILL_CATALOG_PATH, '/tmp/skills.json');

    // Pre-remap secrets and launcher-only variables must NOT be exported to ZoneServer
    for (const forbiddenVar of ['ACTIVE_SECRET', 'RECOVERY_SECRET', 'ZONE_FOLDER', 'ZONE_PORT', 'ZONE_INT_ID']) {
      assert.equal(unsetVars.has(forbiddenVar), true, `${forbiddenVar} must not be exported`);
    }

    assert.equal(fs.existsSync(path.join(baseDir, 'zone-outbox', 'StarterTown')), true);
  } finally {
    fs.rmSync(baseDir, { recursive: true, force: true });
  }
});

test('zone-launch exits non-zero without launching ZoneServer when ZoneManager tunnel is unreachable', () => {
  const { baseDir, curlStub, launchedMarker } = setupFixture({ curlExitCode: 7 });
  try {
    assert.throws(
      () =>
        runZoneLaunch(['StarterTown'], {
          ZONE_LAUNCH_BASE_DIR: toBashPath(baseDir),
          ZONE_LAUNCH_CURL_BIN: toBashPath(curlStub),
        }),
      (err) => err.status !== 0 && /not reachable/.test(String(err.stderr))
    );
    assert.equal(fs.existsSync(launchedMarker), false);
  } finally {
    fs.rmSync(baseDir, { recursive: true, force: true });
  }
});

test('zone-launch switches -logFile via zonectl.conf ZONECTL_LOG_MODE=file', () => {
  const { baseDir, curlStub } = setupFixture({ curlExitCode: 0 });
  try {
    fs.writeFileSync(path.join(baseDir, 'zonectl.conf'), 'ZONECTL_LOG_MODE=file\n', 'utf8');
    const out = runZoneLaunch(['StarterTown'], {
      ZONE_LAUNCH_BASE_DIR: toBashPath(baseDir),
      ZONE_LAUNCH_CURL_BIN: toBashPath(curlStub),
    });
    const args = out
      .trim()
      .split(/\r?\n/)
      .filter((l) => l.startsWith('ARG:'))
      .map((l) => l.slice(4));

    const logFileIndex = args.indexOf('-logFile');
    assert.notEqual(logFileIndex, -1);
    assert.equal(args[logFileIndex + 1], `${toBashPath(baseDir)}/logs/ZoneServer-StarterTown.log`);
  } finally {
    fs.rmSync(baseDir, { recursive: true, force: true });
  }
});
