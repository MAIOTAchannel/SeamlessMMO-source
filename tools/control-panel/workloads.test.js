'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const { HttpInputError } = require('./http-security');
const { createWorkloadsService } = require('./workloads');

test('workloads.scale enforces manifest 2x limits and ZoneManager fixed max of 1', async () => {
  const calls = [];
  const svc = createWorkloadsService({
    runKubectl: async (args) => {
      calls.push(args);
      return { code: 0, stdout: 'scaled', stderr: '' };
    },
  });

  // ZoneManager: max 1
  await assert.rejects(
    () => svc.scale({ kind: 'deploy', name: 'zonemanager', replicas: 2 }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.scale({ kind: 'deploy', name: 'zonemanager', replicas: 1 });

  // Gateway: max 4
  await assert.rejects(
    () => svc.scale({ kind: 'deploy', name: 'gateway', replicas: 5 }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.scale({ kind: 'deploy', name: 'gateway', replicas: 4 });

  // Redis / Auth / Progress: max 2
  await assert.rejects(
    () => svc.scale({ kind: 'deploy', name: 'auth', replicas: 3 }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.scale({ kind: 'deploy', name: 'auth', replicas: 2 });

  // Scale to 0 requires confirmation
  await assert.rejects(
    () => svc.scale({ kind: 'deploy', name: 'gateway', replicas: 0 }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.scale({ kind: 'deploy', name: 'gateway', replicas: 0, confirmName: 'gateway' });

  assert.equal(calls.length, 4);
});

test('workloads.restart requires confirmation and sends only the fixed rollout restart patch', async () => {
  const calls = [];
  const svc = createWorkloadsService({
    nowFn: () => '2026-11-17T00:00:00.000Z',
    runKubectl: async (args) => {
      calls.push(args);
      return { code: 0, stdout: 'deployment.apps/gateway patched', stderr: '' };
    },
  });

  await assert.rejects(
    () => svc.restart({ kind: 'deploy', name: 'gateway' }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );

  await svc.restart({ kind: 'deploy', name: 'gateway', confirmName: 'gateway' });
  assert.equal(calls.length, 1);
  assert.deepEqual(calls[0].slice(0, 4), ['patch', 'deployment', 'gateway', '--type=strategic']);
  assert.equal(calls[0][4], '-p');

  const patch = JSON.parse(calls[0][5]);
  assert.deepEqual(patch, {
    spec: {
      template: {
        metadata: {
          annotations: {
            'kubectl.kubernetes.io/restartedAt': '2026-11-17T00:00:00.000Z',
          },
        },
      },
    },
  });
});
