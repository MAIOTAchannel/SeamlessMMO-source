'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const { createK3sClient, defaultExecFile } = require('./k3s');

test('k3s client calls kubectl directly in Pod mode and prevents overlapping polls', async () => {
  const calls = [];
  let releasePoll;
  const firstPollGate = new Promise((resolve) => {
    releasePoll = resolve;
  });

  const client = createK3sClient({
    namespace: 'default',
    nowFn: () => '2026-11-17T00:00:00.000Z',
    execFileFn: async (cmd, args) => {
      calls.push([cmd, args]);
      if (args.includes('deploy')) {
        await firstPollGate;
        return { code: 0, stdout: JSON.stringify({ items: [{ metadata: { name: 'gateway' }, spec: { replicas: 2 }, status: { readyReplicas: 2, updatedReplicas: 2, availableReplicas: 2 } }] }), stderr: '' };
      }
      if (args.includes('sts')) {
        return { code: 0, stdout: JSON.stringify({ items: [{ metadata: { name: 'progress-postgres' }, spec: { replicas: 1 }, status: { readyReplicas: 1, currentReplicas: 1 } }] }), stderr: '' };
      }
      if (args.includes('pods') && args.includes('-o')) {
        return { code: 0, stdout: JSON.stringify({ items: [{ metadata: { name: 'gateway-0' }, status: { phase: 'Running', containerStatuses: [{ ready: true, restartCount: 1 }] } }] }), stderr: '' };
      }
      if (args.includes('events')) {
        return { code: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
      }
      if (args.includes('top')) {
        return { code: 1, stdout: '', stderr: 'metrics-server unavailable' };
      }
      return { code: 1, stdout: '', stderr: 'unexpected' };
    },
  });

  assert.equal(client.getState().status, 'unfetched');

  const p1 = client.pollOnce();
  const p2 = await client.pollOnce();
  assert.equal(p2.skipped, true);
  assert.equal(p2.reason, 'in_flight');

  releasePoll();
  const r1 = await p1;
  assert.equal(r1.ok, true);
  assert.equal(calls.every(([cmd]) => cmd === 'kubectl'), true);
  assert.equal(calls.length, 5);

  const state = client.getState();
  assert.equal(state.status, 'ok');
  assert.equal(state.stale, false);
  assert.equal(state.metricsAvailable, false);
  // Unavailable metrics must remain null, never 0
  assert.equal(state.pods[0].cpu, null);
  assert.equal(state.pods[0].memory, null);
});

test('k3s client marks state error and stale on timeout/failure without clearing last good data', async () => {
  let failNext = false;
  const client = createK3sClient({
    nowFn: () => '2026-11-17T00:00:00.000Z',
    execFileFn: async (_cmd, args) => {
      if (failNext) {
        return { code: -1, stdout: '', stderr: 'Command timed out after 10000ms', timedOut: true };
      }
      if (args.includes('deploy')) return { code: 0, stdout: JSON.stringify({ items: [{ metadata: { name: 'auth' }, spec: { replicas: 1 }, status: { readyReplicas: 1 } }] }), stderr: '' };
      if (args.includes('sts') || args.includes('pods') || args.includes('events')) return { code: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
      return { code: 0, stdout: '', stderr: '' };
    },
  });

  const okRes = await client.pollOnce();
  assert.equal(okRes.ok, true);
  assert.equal(client.getState().workloads.length, 1);

  failNext = true;
  const errRes = await client.pollOnce();
  assert.equal(errRes.ok, false);
  assert.equal(client.getState().status, 'error');
  assert.equal(client.getState().stale, true);
  assert.equal(client.getState().workloads.length, 1);
});

test('k3s client uses single SSH batch script when CP_K3S_SSH dev switch is enabled', async () => {
  const calls = [];
  const client = createK3sClient({
    sshTarget: 'dev@pi.example.com',
    kubeconfig: '/etc/rancher/k3s/k3s.yaml',
    execFileFn: async (cmd, args) => {
      calls.push([cmd, args]);
      return { code: -1, stdout: '', stderr: 'ssh failed' };
    },
  });

  await client.pollOnce();
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], 'ssh');
  assert.match(calls[0][1][3], /kubectl -n 'default' 'get' 'deploy'/);
});

test('defaultExecFile delivers stdinData to a real child process and kills on timeout', async () => {
  const echoRes = await defaultExecFile(
    process.execPath,
    ['-e', 'process.stdin.pipe(process.stdout);'],
    { input: 'SELECT 1;\n', timeout: 5000 }
  );
  assert.equal(echoRes.code, 0);
  assert.equal(echoRes.timedOut, false);
  assert.equal(echoRes.stdout, 'SELECT 1;\n');

  const closedStdinRes = await defaultExecFile(
    process.execPath,
    ['-e', 'process.stdin.on("end", () => process.stdout.write("EOF")); process.stdin.resume();'],
    { timeout: 5000 }
  );
  assert.equal(closedStdinRes.code, 0);
  assert.equal(closedStdinRes.stdout, 'EOF');

  const timeoutRes = await defaultExecFile(
    process.execPath,
    ['-e', 'setTimeout(() => {}, 10000);'],
    { timeout: 80 }
  );
  assert.equal(timeoutRes.timedOut, true);
  assert.equal(timeoutRes.code, -1);
});

test('cpuQuantityToPercent converts kubectl top CPU quantities to percent of one core and never invents 0', () => {
  const { cpuQuantityToPercent, extractPods } = require('./k3s');
  assert.equal(cpuQuantityToPercent('70m'), 7);
  assert.equal(cpuQuantityToPercent('398m'), 39.8);
  assert.equal(cpuQuantityToPercent('1'), 100);
  assert.equal(cpuQuantityToPercent('2500m'), 250);
  assert.equal(cpuQuantityToPercent('0m'), 0);
  assert.equal(cpuQuantityToPercent('1500000n'), 0.2);
  for (const bad of [undefined, null, '', 'abc', '<unknown>', '-5m', '70x']) {
    assert.equal(cpuQuantityToPercent(bad), null);
  }

  const podsJson = { items: [{ metadata: { name: 'a' }, status: {} }, { metadata: { name: 'b' }, status: {} }] };
  const withMetrics = extractPods(podsJson, new Map([['a', { cpu: '250m', memory: '64Mi' }]]));
  assert.equal(withMetrics[0].cpuPercent, 25);
  assert.equal(withMetrics[0].cpu, '250m');
  assert.equal(withMetrics[1].cpuPercent, null);
  assert.equal(extractPods(podsJson, null)[0].cpuPercent, null);
});
