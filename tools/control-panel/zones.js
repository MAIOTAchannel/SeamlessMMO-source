'use strict';

const http = require('node:http');
const https = require('node:https');
const { execFile, spawn } = require('node:child_process');
const { HttpInputError } = require('./http-security');

const ZONE_NAME_PATTERN = /^[A-Za-z0-9_-]+$/;
const ZONE_ID_PATTERN = /^[A-Za-z0-9-]+$/;
const ALLOWED_ZONECTL_COMMANDS = new Set(['status', 'start', 'stop', 'restart', 'logs']);
const EXPECTED_EXEC_PATH = '/home/maiota/seamless/zone-launch';

function defaultHttpRequest(urlString, { method = 'GET', timeoutMs = 3000 } = {}) {
  return new Promise((resolve, reject) => {
    let parsed;
    try {
      parsed = new URL(urlString);
    } catch (err) {
      reject(err);
      return;
    }
    const client = parsed.protocol === 'https:' ? https : http;
    const req = client.request(
      parsed,
      { method, timeout: timeoutMs },
      (res) => {
        const chunks = [];
        let total = 0;
        res.on('data', (chunk) => {
          total += chunk.length;
          if (total <= 1024 * 1024) chunks.push(chunk);
        });
        res.on('end', () => {
          resolve({
            statusCode: res.statusCode || 0,
            body: Buffer.concat(chunks).toString('utf8'),
          });
        });
      }
    );
    req.on('timeout', () => req.destroy(new Error('ZoneManager request timed out.')));
    req.on('error', reject);
    req.end();
  });
}

function defaultExecFile(cmd, args, options) {
  return new Promise((resolve) => {
    execFile(cmd, args, options, (error, stdout, stderr) => {
      if (error) {
        resolve({
          code: typeof error.code === 'number' ? error.code : -1,
          stdout: String(stdout || ''),
          stderr: String(stderr || error.message || ''),
        });
        return;
      }
      resolve({ code: 0, stdout: String(stdout || ''), stderr: String(stderr || '') });
    });
  });
}

function validateZoneName(zone) {
  if (typeof zone !== 'string' || !ZONE_NAME_PATTERN.test(zone)) {
    throw new HttpInputError(400, 'Invalid zone name.');
  }
  return zone;
}

function validateZoneId(zoneId) {
  if (typeof zoneId !== 'string' || !ZONE_ID_PATTERN.test(zoneId)) {
    throw new HttpInputError(400, 'Invalid zoneId.');
  }
  return zoneId;
}

function computeDrainingSummary(servers) {
  if (!Array.isArray(servers) || servers.length === 0) return 'none';
  const drainingCount = servers.filter((s) => s.draining === true).length;
  if (drainingCount === 0) return 'none';
  if (drainingCount === servers.length) return 'all';
  return 'partial';
}

function normalizeZmZones(rawPayload) {
  const list = Array.isArray(rawPayload?.zones) ? rawPayload.zones : [];
  return list
    .filter((item) => item && typeof item.zoneName === 'string' && item.zoneName.trim())
    .map((item) => {
      const servers = Array.isArray(item.servers)
        ? item.servers
            .filter((s) => s && typeof s.zoneId === 'string' && s.zoneId)
            .map((s) => ({
              zoneId: s.zoneId,
              zoneName: s.zoneName || item.zoneName,
              ip: s.ip || null,
              port: Number.isInteger(s.port) ? s.port : null,
              playerCount: Number.isInteger(s.playerCount) ? s.playerCount : null,
              draining: Boolean(s.draining),
              expiresInSec: Number.isFinite(s.expiresInSec) ? s.expiresInSec : null,
            }))
        : [];
      return {
        name: item.zoneName.trim(),
        serverCount: Number.isInteger(item.serverCount) ? item.serverCount : servers.length,
        playerCount: Number.isInteger(item.playerCount) ? item.playerCount : null,
        drainingSummary: computeDrainingSummary(servers),
        servers,
      };
    });
}

function isExpectedExecPath(execPath) {
  if (!execPath) return true;
  return String(execPath).trim() === EXPECTED_EXEC_PATH;
}

function reconcileZones(zmState, i3State) {
  const zmOk = zmState?.status === 'ok';
  const i3Ok = i3State?.status === 'ok';
  const zmMap = new Map((zmOk && Array.isArray(zmState.zones) ? zmState.zones : []).map((z) => [z.name, z]));
  const i3Map = new Map((i3Ok && Array.isArray(i3State.zones) ? i3State.zones : []).map((z) => [z.name, z]));

  const names = Array.from(new Set([...zmMap.keys(), ...i3Map.keys()])).sort();
  return names.map((name) => {
    const zm = zmMap.get(name) || null;
    const i3 = i3Map.get(name) || null;
    const unitActive = Boolean(i3 && i3.activeState === 'active');
    const unexpectedPath = Boolean(i3 && i3.execPath && !isExpectedExecPath(i3.execPath));

    let discrepancy = 'ok';
    if (!zmOk || !i3Ok) {
      discrepancy = 'partial';
    } else if (zm && !unitActive) {
      discrepancy = 'registered_unit_stopped';
    } else if (!zm && unitActive) {
      discrepancy = 'unit_running_unregistered';
    } else if (unexpectedPath) {
      discrepancy = 'unexpected_exec_path';
    } else if (!zm && !unitActive) {
      discrepancy = 'stopped';
    }

    return {
      name,
      registered: zmOk ? Boolean(zm) : null,
      serverCount: zm ? zm.serverCount : null,
      drainingSummary: zm ? zm.drainingSummary : null,
      servers: zm ? zm.servers : [],
      playerCount: zm ? zm.playerCount : null,
      activeState: i3 ? i3.activeState : null,
      subState: i3 ? i3.subState : null,
      pid: i3 ? i3.pid : null,
      startedAt: i3 ? i3.startedAt : null,
      cpuPercent: i3 && typeof i3.cpuPercent === 'number' ? i3.cpuPercent : null,
      memoryBytes: i3 && Number.isInteger(i3.memoryBytes) ? i3.memoryBytes : null,
      restarts: i3 && Number.isInteger(i3.restarts) ? i3.restarts : null,
      execPath: i3 ? i3.execPath : null,
      unexpectedExecPath: unexpectedPath,
      discrepancy,
    };
  });
}

// zonectl が返す累積 CPU 時間（ナノ秒）の差分から、1 コアを 100% とした使用率を出す。
// 前回の値がない、プロセスが入れ替わった、値が巻き戻った、間隔が取れない場合は null（0 にしない）。
function computeZoneCpuPercent(previous, current, elapsedMs) {
  if (!previous || !current) return null;
  if (!Number.isInteger(previous.cpuUsageNSec) || !Number.isInteger(current.cpuUsageNSec)) return null;
  if (previous.pid === null || previous.pid !== current.pid) return null;
  if (!(elapsedMs > 0)) return null;
  const deltaNSec = current.cpuUsageNSec - previous.cpuUsageNSec;
  if (deltaNSec < 0) return null;
  return Math.round((deltaNSec / (elapsedMs * 1e6)) * 1000) / 10;
}

function parseSshPort(rawPort) {
  if (rawPort === undefined || rawPort === null || rawPort === '') {
    return 22;
  }
  const text = typeof rawPort === 'number' ? String(rawPort) : String(rawPort);
  if (!/^[0-9]+$/.test(text)) {
    return null;
  }
  const port = Number(text);
  return Number.isInteger(port) && port >= 1 && port <= 65535 ? port : null;
}

function createZonesService(options = {}) {
  const zmUrl = (options.zmUrl ?? process.env.CP_ZONEMANAGER_URL ?? 'http://zonemanager.default.svc.cluster.local:7060').replace(/\/+$/, '');
  const sshHost = (options.sshHost ?? process.env.CP_I3_SSH_HOST ?? '').trim();
  const rawSshPort = options.sshPort ?? process.env.CP_I3_SSH_PORT;
  const sshPort = parseSshPort(rawSshPort);
  const sshUser = (options.sshUser ?? process.env.CP_I3_SSH_USER ?? '').trim();
  const sshKeyPath = (options.sshKeyPath ?? process.env.CP_I3_SSH_KEY_PATH ?? '').trim();
  const sshKnownHostsPath = (options.sshKnownHostsPath ?? process.env.CP_I3_SSH_KNOWN_HOSTS_PATH ?? '').trim();
  const httpRequestFn = options.httpRequestFn || defaultHttpRequest;
  const execFileFn = options.execFileFn || defaultExecFile;
  const spawnFn = options.spawnFn || spawn;
  const nowFn = options.nowFn || (() => new Date().toISOString());

  const monotonicNowMs = options.monotonicNowMs || (() => Number(process.hrtime.bigint() / 1_000_000n));
  let lastCpuSample = null;
  let refreshInFlight = false;
  const zmState = { status: 'unfetched', stale: false, lastSuccessAt: null, lastError: null, zones: null };
  const i3State = { status: 'unfetched', stale: false, lastSuccessAt: null, lastError: null, zones: null };

  function buildSshArgs(zonectlCommand) {
    if (!sshHost || !sshUser || !sshKeyPath || !sshKnownHostsPath || sshPort === null) {
      throw new HttpInputError(503, 'i3 SSH configuration is incomplete or invalid.');
    }
    const parts = zonectlCommand.trim().split(/\s+/);
    if (!ALLOWED_ZONECTL_COMMANDS.has(parts[0])) {
      throw new HttpInputError(400, 'Disallowed zonectl command.');
    }
    return [
      '-p', String(sshPort),
      '-o', 'BatchMode=yes',
      '-o', 'StrictHostKeyChecking=yes',
      '-o', `UserKnownHostsFile=${sshKnownHostsPath}`,
      '-o', 'IdentitiesOnly=yes',
      '-i', sshKeyPath,
      `${sshUser}@${sshHost}`,
      zonectlCommand,
    ];
  }

  async function refreshZoneManager() {
    try {
      const res = await httpRequestFn(`${zmUrl}/api/zones`, { method: 'GET', timeoutMs: 3000 });
      if (res.statusCode < 200 || res.statusCode >= 300) {
        throw new Error(`ZoneManager returned HTTP ${res.statusCode}`);
      }
      const parsed = JSON.parse(res.body || '{}');
      zmState.zones = normalizeZmZones(parsed);
      zmState.status = 'ok';
      zmState.stale = false;
      zmState.lastSuccessAt = nowFn();
      zmState.lastError = null;
    } catch (err) {
      zmState.status = 'error';
      zmState.stale = zmState.lastSuccessAt !== null;
      zmState.lastError = err?.message || 'ZoneManager unreachable';
    }
    return { ...zmState };
  }

  async function refreshI3Status() {
    try {
      const args = buildSshArgs('status');
      const res = await execFileFn('ssh', args, { timeout: 5000, maxBuffer: 1024 * 1024 });
      if (res.code !== 0) {
        throw new Error(res.stderr || `zonectl status failed (exit ${res.code})`);
      }
      const parsed = JSON.parse(res.stdout || '{}');
      if (!Array.isArray(parsed.zones)) {
        throw new Error('Invalid zonectl status JSON');
      }
      const sampledAtMs = monotonicNowMs();
      const elapsedMs = lastCpuSample ? sampledAtMs - lastCpuSample.atMs : 0;
      i3State.zones = parsed.zones.map((zone) => ({
        ...zone,
        cpuPercent: computeZoneCpuPercent(lastCpuSample?.byName.get(zone?.name), zone, elapsedMs),
      }));
      lastCpuSample = {
        atMs: sampledAtMs,
        byName: new Map(parsed.zones.map((zone) => [zone?.name, { pid: zone?.pid ?? null, cpuUsageNSec: zone?.cpuUsageNSec }])),
      };
      i3State.status = 'ok';
      i3State.stale = false;
      i3State.lastSuccessAt = nowFn();
      i3State.lastError = null;
    } catch (err) {
      i3State.status = 'error';
      i3State.stale = i3State.lastSuccessAt !== null;
      i3State.lastError = err?.message || 'i3 unreachable';
    }
    return { ...i3State };
  }

  async function refreshAll() {
    if (refreshInFlight) {
      return { skipped: true, reason: 'in_flight', snapshot: getSnapshot() };
    }
    refreshInFlight = true;
    try {
      await Promise.all([refreshZoneManager(), refreshI3Status()]);
      return { skipped: false, snapshot: getSnapshot() };
    } finally {
      refreshInFlight = false;
    }
  }

  function getSnapshot() {
    return {
      zoneManager: { ...zmState },
      i3: { ...i3State },
      zones: reconcileZones(zmState, i3State),
    };
  }

  function findKnownServerByZoneId(zoneId) {
    if (zmState.status !== 'ok' || !Array.isArray(zmState.zones)) return null;
    for (const z of zmState.zones) {
      for (const s of z.servers || []) {
        if (s.zoneId === zoneId) return s;
      }
    }
    return null;
  }

  async function setDrain(zoneId, drain) {
    validateZoneId(zoneId);
    const knownServer = findKnownServerByZoneId(zoneId);
    if (!knownServer) {
      throw new HttpInputError(404, `Unknown zoneId: ${zoneId}`);
    }

    const action = drain ? 'drain' : 'undrain';
    let res;
    try {
      res = await httpRequestFn(`${zmUrl}/api/zones/${encodeURIComponent(zoneId)}/${action}`, {
        method: 'POST',
        timeoutMs: 3000,
      });
    } catch (err) {
      throw new HttpInputError(503, `ZoneManager unreachable: ${err.message}`);
    }
    if (res.statusCode === 409) {
      throw new HttpInputError(409, `ZoneManager ${action} conflict (HTTP 409).`);
    }
    if (res.statusCode === 404) {
      throw new HttpInputError(404, `ZoneManager ${action} not found (HTTP 404).`);
    }
    if (res.statusCode < 200 || res.statusCode >= 300) {
      throw new HttpInputError(res.statusCode >= 500 ? 502 : 400, `ZoneManager ${action} failed (HTTP ${res.statusCode}).`);
    }
    await refreshZoneManager();
    return { ok: true, zoneId, zoneName: knownServer.zoneName, action };
  }

  async function controlZone({ zone, action, confirmName }) {
    validateZoneName(zone);
    if (action !== 'start' && action !== 'stop' && action !== 'restart') {
      throw new HttpInputError(400, 'Zone action must be start, stop, or restart.');
    }

    if (action === 'stop' || action === 'restart') {
      await refreshZoneManager();
      const zmZone = zmState.status === 'ok' && Array.isArray(zmState.zones)
        ? zmState.zones.find((z) => z.name === zone)
        : null;
      const playerCount = zmZone ? zmZone.playerCount : null;
      const needsConfirm = zmState.status !== 'ok' || playerCount === null || playerCount > 0;
      if (needsConfirm) {
        if (typeof confirmName !== 'string' || confirmName.trim() !== zone) {
          const err = new HttpInputError(
            409,
            playerCount !== null && playerCount > 0
              ? `Zone "${zone}" has ${playerCount} active player(s). Drain first or confirm by entering "${zone}".`
              : `Confirm ${action} by entering "${zone}".`
          );
          err.details = { playerCount, drainRecommended: true };
          throw err;
        }
      }
    }

    let args;
    try {
      args = buildSshArgs(`${action} ${zone}`);
    } catch (err) {
      throw err instanceof HttpInputError ? err : new HttpInputError(503, err.message);
    }

    const res = await execFileFn('ssh', args, { timeout: 15_000, maxBuffer: 1024 * 1024 });
    if (res.code !== 0) {
      throw new HttpInputError(503, res.stderr || `i3 zonectl ${action} failed.`);
    }
    await refreshI3Status();
    return { ok: true, zone, action };
  }

  function streamZoneLogs(zone, { onData, onError, onClose } = {}) {
    validateZoneName(zone);
    const args = buildSshArgs(`logs ${zone}`);
    const child = spawnFn('ssh', args, { stdio: ['pipe', 'pipe', 'pipe'] });
    child.stdout?.on('data', (chunk) => onData?.(chunk.toString('utf8')));
    child.stderr?.on('data', (chunk) => onError?.(chunk.toString('utf8')));
    child.on('error', (err) => onError?.(err.message));
    child.on('close', (code) => onClose?.(code));
    return {
      kill() {
        try {
          child.stdin?.end();
        } catch {
          // ignore
        }
        if (!child.killed) {
          child.kill('SIGTERM');
        }
      },
    };
  }

  return {
    controlZone,
    getSnapshot,
    refreshAll,
    refreshI3Status,
    refreshZoneManager,
    setDrain,
    streamZoneLogs,
  };
}

module.exports = {
  ALLOWED_ZONECTL_COMMANDS,
  EXPECTED_EXEC_PATH,
  computeDrainingSummary,
  computeZoneCpuPercent,
  createZonesService,
  isExpectedExecPath,
  normalizeZmZones,
  parseSshPort,
  reconcileZones,
  validateZoneId,
  validateZoneName,
};
