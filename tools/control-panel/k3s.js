'use strict';

const { spawn } = require('node:child_process');
const { buildBatchRemoteScript, parseBatchOutput } = require('./k3s-batch');
const { buildKubectlRemoteCommand, isKubernetesResourceName } = require('./http-security');

const DEFAULT_NAMESPACE = 'default';
const DEFAULT_KUBECONFIG = '/etc/rancher/k3s/k3s.yaml';
const DEFAULT_TIMEOUT_MS = 10_000;
const DEFAULT_POLL_INTERVAL_MS = 15_000;
const DEFAULT_MAX_BUFFER = 4 * 1024 * 1024;

function defaultExecFile(cmd, args, options = {}) {
  const timeoutMs = options.timeout ?? DEFAULT_TIMEOUT_MS;
  const maxBuffer = options.maxBuffer ?? DEFAULT_MAX_BUFFER;
  const stdinData = options.input;

  return new Promise((resolve) => {
    const child = spawn(cmd, args, { stdio: ['pipe', 'pipe', 'pipe'] });
    const stdoutChunks = [];
    const stderrChunks = [];
    let stdoutBytes = 0;
    let stderrBytes = 0;
    let timedOut = false;
    let bufferExceeded = false;
    let settled = false;

    const finish = (code, fallbackErr) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      const stdout = Buffer.concat(stdoutChunks).toString('utf8');
      let stderr = Buffer.concat(stderrChunks).toString('utf8');
      if (timedOut) {
        stderr = `Command timed out after ${timeoutMs}ms`;
      } else if (bufferExceeded) {
        stderr = `Command output exceeded ${maxBuffer} bytes`;
      } else if (fallbackErr && !stderr) {
        stderr = fallbackErr;
      }
      resolve({
        code: timedOut || bufferExceeded ? -1 : (typeof code === 'number' ? code : -1),
        stdout,
        stderr,
        timedOut,
      });
    };

    const timer = timeoutMs > 0
      ? setTimeout(() => {
          timedOut = true;
          try {
            child.kill('SIGTERM');
          } catch {
            // ignore
          }
        }, timeoutMs)
      : null;
    timer?.unref?.();

    child.stdout.on('data', (chunk) => {
      stdoutBytes += chunk.length;
      if (stdoutBytes > maxBuffer) {
        bufferExceeded = true;
        try {
          child.kill('SIGTERM');
        } catch {
          // ignore
        }
        return;
      }
      stdoutChunks.push(chunk);
    });

    child.stderr.on('data', (chunk) => {
      stderrBytes += chunk.length;
      if (stderrBytes > maxBuffer) {
        bufferExceeded = true;
        try {
          child.kill('SIGTERM');
        } catch {
          // ignore
        }
        return;
      }
      stderrChunks.push(chunk);
    });

    child.on('error', (err) => finish(-1, err.message));
    child.on('close', (code) => finish(code));

    child.stdin.on('error', () => {});
    if (stdinData !== undefined && stdinData !== null) {
      child.stdin.end(stdinData);
    } else {
      child.stdin.end();
    }
  });
}

function parseTopPodsOutput(stdout) {
  const map = new Map();
  for (const line of String(stdout || '').split(/\r?\n/)) {
    const trimmed = line.trim();
    if (!trimmed) continue;
    const parts = trimmed.split(/\s+/);
    if (parts.length < 3) continue;
    map.set(parts[0], { cpu: parts[1], memory: parts[2] });
  }
  return map;
}

// `kubectl top` の CPU 表記（"70m"、"1"、"1500000n" など）を、1 コアを 100% とした割合に直す。
// 読めない値は null（0 にしない）。
function cpuQuantityToPercent(quantity) {
  const match = /^(\d+(?:\.\d+)?)(n|u|m)?$/.exec(String(quantity ?? '').trim());
  if (!match) return null;
  const divisor = { n: 1e9, u: 1e6, m: 1e3 }[match[2]] ?? 1;
  const cores = Number(match[1]) / divisor;
  return Number.isFinite(cores) ? Math.round(cores * 1000) / 10 : null;
}

function extractWorkloads(deployJson, stsJson) {
  const workloads = [];
  const pushItems = (kind, list) => {
    for (const item of Array.isArray(list?.items) ? list.items : []) {
      const name = item?.metadata?.name;
      if (!name) continue;
      const desired = Number.isInteger(item?.spec?.replicas) ? item.spec.replicas : null;
      const ready = Number.isInteger(item?.status?.readyReplicas) ? item.status.readyReplicas : 0;
      const updated = Number.isInteger(item?.status?.updatedReplicas) ? item.status.updatedReplicas : 0;
      const available = Number.isInteger(item?.status?.availableReplicas)
        ? item.status.availableReplicas
        : (Number.isInteger(item?.status?.currentReplicas) ? item.status.currentReplicas : 0);
      workloads.push({
        kind,
        name,
        desired,
        ready,
        updated,
        available,
        createdAt: item?.metadata?.creationTimestamp || null,
      });
    }
  };
  pushItems('deploy', deployJson);
  pushItems('sts', stsJson);
  workloads.sort((a, b) => `${a.kind}/${a.name}`.localeCompare(`${b.kind}/${b.name}`));
  return workloads;
}

function extractPods(podsJson, metricsMap) {
  const pods = [];
  for (const item of Array.isArray(podsJson?.items) ? podsJson.items : []) {
    const name = item?.metadata?.name;
    if (!name) continue;
    const statuses = Array.isArray(item?.status?.containerStatuses) ? item.status.containerStatuses : [];
    const restarts = statuses.reduce((sum, s) => sum + (Number.isInteger(s?.restartCount) ? s.restartCount : 0), 0);
    const readyCount = statuses.filter((s) => s?.ready === true).length;
    const metrics = metricsMap ? metricsMap.get(name) || null : null;
    pods.push({
      name,
      phase: item?.status?.phase || 'Unknown',
      ready: `${readyCount}/${statuses.length}`,
      restarts,
      node: item?.spec?.nodeName || null,
      startedAt: item?.status?.startTime || null,
      cpu: metrics ? metrics.cpu : null,
      cpuPercent: metrics ? cpuQuantityToPercent(metrics.cpu) : null,
      memory: metrics ? metrics.memory : null,
    });
  }
  pods.sort((a, b) => a.name.localeCompare(b.name));
  return pods;
}

function extractEvents(eventsJson) {
  const items = Array.isArray(eventsJson?.items) ? eventsJson.items : [];
  return items
    .map((ev) => ({
      type: ev?.type || 'Normal',
      reason: ev?.reason || '',
      object: ev?.involvedObject ? `${ev.involvedObject.kind || ''}/${ev.involvedObject.name || ''}` : '',
      message: ev?.message || '',
      lastTimestamp: ev?.lastTimestamp || ev?.eventTime || ev?.metadata?.creationTimestamp || null,
    }))
    .sort((a, b) => String(b.lastTimestamp || '').localeCompare(String(a.lastTimestamp || '')))
    .slice(0, 30);
}

function createK3sClient(options = {}) {
  const namespace = options.namespace || process.env.CP_K3S_NAMESPACE || DEFAULT_NAMESPACE;
  // 開発機専用の単一切替（Pod 内では未設定にし、kubectl を直接呼ぶ）
  const sshTarget = (options.sshTarget ?? process.env.CP_K3S_SSH ?? '').trim();
  const kubeconfig = options.kubeconfig || process.env.CP_K3S_KUBECONFIG || DEFAULT_KUBECONFIG;
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const execFileFn = options.execFileFn || defaultExecFile;
  const spawnFn = options.spawnFn || spawn;
  const nowFn = options.nowFn || (() => new Date().toISOString());

  let inFlight = false;
  let pollTimer = null;
  const state = {
    status: 'unfetched',
    stale: false,
    lastAttemptAt: null,
    lastSuccessAt: null,
    lastError: null,
    workloads: null,
    pods: null,
    events: null,
    metricsAvailable: false,
  };

  async function runKubectl(args, { stdinData, timeout = timeoutMs } = {}) {
    if (sshTarget) {
      const remoteCmd = buildKubectlRemoteCommand(kubeconfig, namespace, args);
      return execFileFn('ssh', ['-o', 'BatchMode=yes', sshTarget, remoteCmd], {
        timeout,
        maxBuffer: 4 * 1024 * 1024,
        input: stdinData,
      });
    }
    return execFileFn('kubectl', ['-n', namespace, ...args], {
      timeout,
      maxBuffer: 4 * 1024 * 1024,
      input: stdinData,
    });
  }

  async function runKubectlBatch(commands, timeout = timeoutMs) {
    if (!sshTarget) {
      return Promise.all(commands.map((args) => runKubectl(args, { timeout })));
    }
    const remoteCommands = commands.map((args) => buildKubectlRemoteCommand(kubeconfig, namespace, args));
    const { script, marker } = buildBatchRemoteScript(remoteCommands);
    const res = await execFileFn('ssh', ['-o', 'BatchMode=yes', sshTarget, script], {
      timeout,
      maxBuffer: 8 * 1024 * 1024,
    });
    if (res.code !== 0 && !res.stdout) {
      return commands.map(() => ({ code: res.code, stdout: '', stderr: res.stderr, timedOut: res.timedOut }));
    }
    return parseBatchOutput(res.stdout, marker, commands.length).map((entry) => ({
      ...entry,
      stderr: entry.code === 0 ? '' : (res.stderr || 'kubectl batch command failed'),
      timedOut: res.timedOut,
    }));
  }

  async function pollOnce() {
    if (inFlight) {
      return { skipped: true, reason: 'in_flight', state: getState() };
    }
    inFlight = true;
    const attemptAt = nowFn();
    state.lastAttemptAt = attemptAt;

    try {
      const results = await runKubectlBatch([
        ['get', 'deploy', '-o', 'json'],
        ['get', 'sts', '-o', 'json'],
        ['get', 'pods', '-o', 'json'],
        ['get', 'events', '--sort-by=.lastTimestamp', '-o', 'json'],
        ['top', 'pods', '--no-headers'],
      ]);

      const [deployRes, stsRes, podsRes, eventsRes, topRes] = results;
      if (deployRes.code !== 0 || stsRes.code !== 0 || podsRes.code !== 0) {
        const failed = [deployRes, stsRes, podsRes].find((r) => r.code !== 0);
        throw new Error(failed?.stderr || 'kubectl state query failed.');
      }

      const deployJson = JSON.parse(deployRes.stdout);
      const stsJson = JSON.parse(stsRes.stdout);
      const podsJson = JSON.parse(podsRes.stdout);
      const eventsJson = eventsRes.code === 0 && eventsRes.stdout ? JSON.parse(eventsRes.stdout) : { items: [] };
      const metricsAvailable = topRes.code === 0;
      const metricsMap = metricsAvailable ? parseTopPodsOutput(topRes.stdout) : null;

      state.workloads = extractWorkloads(deployJson, stsJson);
      state.pods = extractPods(podsJson, metricsMap);
      state.events = extractEvents(eventsJson);
      state.metricsAvailable = metricsAvailable;
      state.status = 'ok';
      state.stale = false;
      state.lastSuccessAt = attemptAt;
      state.lastError = null;
      return { skipped: false, ok: true, state: getState() };
    } catch (err) {
      state.status = 'error';
      state.stale = state.lastSuccessAt !== null;
      state.lastError = err?.message || 'k3s poll failed';
      return { skipped: false, ok: false, error: state.lastError, state: getState() };
    } finally {
      inFlight = false;
    }
  }

  function getState() {
    return {
      status: state.status,
      stale: state.stale,
      lastAttemptAt: state.lastAttemptAt,
      lastSuccessAt: state.lastSuccessAt,
      lastError: state.lastError,
      metricsAvailable: state.metricsAvailable,
      workloads: state.workloads,
      pods: state.pods,
      events: state.events,
    };
  }

  function startPolling(intervalMs = DEFAULT_POLL_INTERVAL_MS, onUpdate) {
    if (pollTimer) return;
    const run = async () => {
      const res = await pollOnce();
      if (!res.skipped && typeof onUpdate === 'function') {
        onUpdate(res.state);
      }
    };
    void run();
    pollTimer = setInterval(run, intervalMs);
    pollTimer.unref?.();
  }

  function stopPolling() {
    if (pollTimer) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
  }

  function streamPodLogs(podName, { tailLines = 100, onData, onError, onClose } = {}) {
    if (!isKubernetesResourceName(podName)) {
      throw new Error('Invalid pod name.');
    }
    const tail = Number.isInteger(tailLines) && tailLines >= 1 && tailLines <= 1000 ? tailLines : 100;
    const kubectlArgs = ['logs', '-f', `--tail=${tail}`, podName];
    const child = sshTarget
      ? spawnFn('ssh', ['-o', 'BatchMode=yes', sshTarget, buildKubectlRemoteCommand(kubeconfig, namespace, kubectlArgs)], {
          stdio: ['ignore', 'pipe', 'pipe'],
        })
      : spawnFn('kubectl', ['-n', namespace, ...kubectlArgs], {
          stdio: ['ignore', 'pipe', 'pipe'],
        });

    child.stdout?.on('data', (chunk) => onData?.(chunk.toString('utf8')));
    child.stderr?.on('data', (chunk) => onError?.(chunk.toString('utf8')));
    child.on('error', (err) => onError?.(err.message));
    child.on('close', (code) => onClose?.(code));

    return {
      kill() {
        if (!child.killed) {
          child.kill('SIGTERM');
        }
      },
    };
  }

  return {
    getState,
    isPollingInFlight: () => inFlight,
    pollOnce,
    runKubectl,
    startPolling,
    stopPolling,
    streamPodLogs,
  };
}

module.exports = {
  DEFAULT_NAMESPACE,
  DEFAULT_POLL_INTERVAL_MS,
  DEFAULT_TIMEOUT_MS,
  cpuQuantityToPercent,
  createK3sClient,
  defaultExecFile,
  extractEvents,
  extractPods,
  extractWorkloads,
  parseTopPodsOutput,
};
