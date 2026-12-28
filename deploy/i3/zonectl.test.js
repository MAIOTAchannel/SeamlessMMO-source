'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');

const {
  buildLogsInvocation,
  executeCommand,
  listValidZones,
  loadConfig,
  parseCommandArgs,
  parseSystemctlShow,
} = require('./zonectl');

function createTempZonesDir(zoneNames) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'zonectl-test-'));
  const zonesDir = path.join(dir, 'zones');
  fs.mkdirSync(zonesDir, { recursive: true });
  for (const name of zoneNames) {
    fs.writeFileSync(path.join(zonesDir, `${name}.env`), `ZONE_NAME=${name}\n`, 'utf8');
  }
  return { dir, zonesDir };
}

test('parseCommandArgs accepts only the 5 allowed commands and valid arguments', () => {
  assert.deepEqual(parseCommandArgs(['status']), { cmd: 'status', zone: null });
  assert.deepEqual(parseCommandArgs(['start', 'StarterTown']), { cmd: 'start', zone: 'StarterTown' });
  assert.deepEqual(parseCommandArgs(['stop', 'StarterTownWest']), { cmd: 'stop', zone: 'StarterTownWest' });
  assert.deepEqual(parseCommandArgs(['restart', 'StarterTownEast']), { cmd: 'restart', zone: 'StarterTownEast' });
  assert.deepEqual(parseCommandArgs(['logs', 'StarterTownSouth']), { cmd: 'logs', zone: 'StarterTownSouth' });

  // SSH_ORIGINAL_COMMAND
  assert.deepEqual(parseCommandArgs([], 'status'), { cmd: 'status', zone: null });
  assert.deepEqual(parseCommandArgs([], 'restart   StarterTown'), { cmd: 'restart', zone: 'StarterTown' });
});

test('parseCommandArgs rejects unknown commands, extra args, and shell injection', () => {
  assert.throws(() => parseCommandArgs([]), /Command is required/);
  assert.throws(() => parseCommandArgs(['bash']), /Unknown command/);
  assert.throws(() => parseCommandArgs(['exec', 'StarterTown']), /Unknown command/);
  assert.throws(() => parseCommandArgs(['env']), /Unknown command/);
  assert.throws(() => parseCommandArgs(['status', 'StarterTown']), /does not accept arguments/);
  assert.throws(() => parseCommandArgs(['start']), /requires exactly one zone name/);
  assert.throws(() => parseCommandArgs(['start', 'StarterTown', 'extra']), /requires exactly one zone name/);
  assert.throws(() => parseCommandArgs(['start', '../etc/passwd']), /Invalid zone name/);
  assert.throws(() => parseCommandArgs(['start', 'StarterTown.service']), /Invalid zone name/);
  assert.throws(() => parseCommandArgs([], ''), /Empty command/);
  assert.throws(() => parseCommandArgs([], 'start StarterTown; id'), /disallowed characters/);
  assert.throws(() => parseCommandArgs([], 'start $(whoami)'), /disallowed characters/);
  assert.throws(() => parseCommandArgs([], 'logs StarterTown\nid'), /disallowed characters/);
});

test('executeCommand status returns all 4 zones with systemctl properties', () => {
  const { dir, zonesDir } = createTempZonesDir([
    'StarterTown',
    'StarterTownEast',
    'StarterTownSouth',
    'StarterTownWest',
  ]);
  try {
    const config = loadConfig({ ZONECTL_BASE_DIR: dir, ZONECTL_ZONES_DIR: zonesDir });
    const calls = [];
    const result = executeCommand({ cmd: 'status', zone: null }, config, {
      runSync: (cmd, args) => {
        calls.push([cmd, args]);
        const unit = args[1];
        if (unit.includes('StarterTownEast')) {
          return [
            'ActiveState=inactive',
            'SubState=dead',
            'MainPID=0',
            'ExecMainStartTimestamp=',
            'ExecStart={ path=/home/maiota/seamless/zone-builds/StarterTownEast/ZoneServer.x86_64 ; argv[]=/home/maiota/seamless/zone-builds/StarterTownEast/ZoneServer.x86_64 }',
          ].join('\n');
        }
        return [
          'ActiveState=active',
          'SubState=running',
          'MainPID=12345',
          'ExecMainStartTimestamp=Mon 2026-11-16 10:00:00 JST',
          'ExecStart={ path=/home/maiota/seamless/zone-builds/StarterTown/ZoneServer.x86_64 ; argv[]=/home/maiota/seamless/zone-builds/StarterTown/ZoneServer.x86_64 }',
        ].join('\n');
      },
    });

    assert.equal(result.type, 'json');
    assert.equal(result.payload.zones.length, 4);
    assert.deepEqual(result.payload.zones.map((z) => z.name), [
      'StarterTown',
      'StarterTownEast',
      'StarterTownSouth',
      'StarterTownWest',
    ]);
    assert.equal(result.payload.zones[0].activeState, 'active');
    assert.equal(result.payload.zones[0].pid, 12345);
    assert.equal(result.payload.zones[0].execPath, '/home/maiota/seamless/zone-builds/StarterTown/ZoneServer.x86_64');
    assert.equal(result.payload.zones[1].activeState, 'inactive');
    assert.equal(result.payload.zones[1].pid, null);
    assert.equal(calls.length, 4);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('executeCommand rejects unknown zone names not present in zones directory', () => {
  const { dir, zonesDir } = createTempZonesDir(['StarterTown']);
  try {
    const config = loadConfig({ ZONECTL_BASE_DIR: dir, ZONECTL_ZONES_DIR: zonesDir });
    assert.throws(
      () => executeCommand({ cmd: 'start', zone: 'NotConfiguredZone' }, config, { runSync: () => '' }),
      /Unknown zone: NotConfiguredZone/
    );
    assert.throws(
      () => executeCommand({ cmd: 'logs', zone: 'NotConfiguredZone' }, config, { runSync: () => '' }),
      /Unknown zone: NotConfiguredZone/
    );
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('executeCommand start/stop/restart invoke systemctl via sudo -n by default', () => {
  const { dir, zonesDir } = createTempZonesDir(['StarterTown']);
  try {
    const config = loadConfig({ ZONECTL_BASE_DIR: dir, ZONECTL_ZONES_DIR: zonesDir });
    const calls = [];
    const res = executeCommand({ cmd: 'restart', zone: 'StarterTown' }, config, {
      runSync: (cmd, args) => {
        calls.push([cmd, args]);
        return '';
      },
    });
    assert.deepEqual(calls, [['sudo', ['-n', 'systemctl', 'restart', 'seamless-zone@StarterTown.service']]]);
    assert.equal(res.payload.ok, true);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('buildLogsInvocation switches between journald and file output', () => {
  const { dir, zonesDir } = createTempZonesDir(['StarterTown']);
  try {
    const journalConfig = loadConfig({
      ZONECTL_BASE_DIR: dir,
      ZONECTL_ZONES_DIR: zonesDir,
      ZONECTL_LOG_MODE: 'journal',
    });
    assert.deepEqual(buildLogsInvocation(journalConfig, 'StarterTown'), {
      command: 'journalctl',
      args: ['-u', 'seamless-zone@StarterTown.service', '-f', '-n', '100', '--no-pager'],
    });

    const fileConfig = loadConfig({
      ZONECTL_BASE_DIR: dir,
      ZONECTL_ZONES_DIR: zonesDir,
      ZONECTL_LOG_MODE: 'file',
    });
    assert.deepEqual(buildLogsInvocation(fileConfig, 'StarterTown'), {
      command: 'tail',
      args: ['-n', '100', '-F', path.join(dir, 'logs', 'ZoneServer-StarterTown.log')],
    });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('status includes cumulative CPU time, memory and restart count, and leaves unset values null', () => {
  const { dir, zonesDir } = createTempZonesDir(['StarterTown', 'StarterTownEast']);
  try {
    const config = loadConfig({ ZONECTL_BASE_DIR: dir, ZONECTL_ZONES_DIR: zonesDir });
    const calls = [];
    const result = executeCommand({ cmd: 'status', zone: null }, config, {
      runSync: (cmd, args) => {
        calls.push([cmd, args]);
        if (args[1].includes('StarterTownEast')) {
          return [
            'ActiveState=inactive',
            'SubState=dead',
            'MainPID=0',
            'ExecMainStartTimestamp=',
            'ExecStart={ path=/home/maiota/seamless/zone-launch ; argv[]=/home/maiota/seamless/zone-launch StarterTownEast }',
            'CPUUsageNSec=[not set]',
            'MemoryCurrent=[not set]',
            'NRestarts=2',
          ].join('\n');
        }
        return [
          'ActiveState=active',
          'SubState=running',
          'MainPID=3569319',
          'ExecMainStartTimestamp=Tue 2026-11-17 14:42:34 JST',
          'ExecStart={ path=/home/maiota/seamless/zone-launch ; argv[]=/home/maiota/seamless/zone-launch StarterTown }',
          'CPUUsageNSec=346326185000',
          'MemoryCurrent=344092672',
          'NRestarts=0',
        ].join('\n');
      },
    });

    assert.match(calls[0][1].join(' '), /CPUUsageNSec,MemoryCurrent,NRestarts/);
    const byName = Object.fromEntries(result.payload.zones.map((z) => [z.name, z]));
    assert.equal(byName.StarterTown.cpuUsageNSec, 346326185000);
    assert.equal(byName.StarterTown.memoryBytes, 344092672);
    assert.equal(byName.StarterTown.restarts, 0);
    assert.equal(byName.StarterTownEast.cpuUsageNSec, null);
    assert.equal(byName.StarterTownEast.memoryBytes, null);
    assert.equal(byName.StarterTownEast.restarts, 2);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
