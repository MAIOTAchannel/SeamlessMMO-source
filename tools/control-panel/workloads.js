'use strict';

const {
  HttpInputError,
  isKubernetesResourceName,
  normalizeKubernetesWorkloadKind,
  verifyDestructiveConfirmation,
} = require('./http-security');

// マニフェスト規定値の2倍を上限とし、ZoneManager は 1 固定（§4.7）
const WORKLOAD_MAX_REPLICAS = Object.freeze({
  redis: 2,
  auth: 2,
  progress: 2,
  zonemanager: 1,
  gateway: 4,
});
const DEFAULT_MAX_REPLICAS = 2;

function getMaxReplicasForWorkload(name) {
  return Object.prototype.hasOwnProperty.call(WORKLOAD_MAX_REPLICAS, name)
    ? WORKLOAD_MAX_REPLICAS[name]
    : DEFAULT_MAX_REPLICAS;
}

function buildRolloutRestartPatch(timestampIso = new Date().toISOString()) {
  return JSON.stringify({
    spec: {
      template: {
        metadata: {
          annotations: {
            'kubectl.kubernetes.io/restartedAt': String(timestampIso),
          },
        },
      },
    },
  });
}

function createWorkloadsService({ runKubectl, nowFn = () => new Date().toISOString() }) {
  if (typeof runKubectl !== 'function') {
    throw new TypeError('runKubectl is required.');
  }

  async function scale({ kind = 'deploy', name, replicas, confirmName }) {
    const normalizedKind = normalizeKubernetesWorkloadKind(kind);
    if (normalizedKind !== 'deploy') {
      throw new HttpInputError(400, 'scale is only supported for Deployment workloads.');
    }
    if (!isKubernetesResourceName(name)) {
      throw new HttpInputError(400, 'Invalid Kubernetes workload name.');
    }
    const count = Number(replicas);
    const maxReplicas = getMaxReplicasForWorkload(name);
    if (!Number.isInteger(count) || count < 0 || count > maxReplicas) {
      if (name === 'zonemanager') {
        throw new HttpInputError(400, 'ZoneManager replicas must be 0 or 1.');
      }
      throw new HttpInputError(400, `replicas for ${name} must be an integer between 0 and ${maxReplicas}.`);
    }
    if (count === 0) {
      verifyDestructiveConfirmation(name, confirmName);
    }

    const res = await runKubectl(['scale', `deploy/${name}`, `--replicas=${count}`]);
    if (res.code !== 0) {
      throw new HttpInputError(502, res.stderr || res.stdout || 'kubectl scale failed.');
    }
    return { ok: true, kind: 'deploy', name, replicas: count, output: String(res.stdout || '').trim() };
  }

  async function restart({ kind = 'deploy', name, confirmName }) {
    const normalizedKind = normalizeKubernetesWorkloadKind(kind);
    if (normalizedKind !== 'deploy') {
      throw new HttpInputError(400, 'rollout restart is only supported for Deployment workloads.');
    }
    if (!isKubernetesResourceName(name)) {
      throw new HttpInputError(400, 'Invalid Kubernetes workload name.');
    }
    verifyDestructiveConfirmation(name, confirmName);

    const patchJson = buildRolloutRestartPatch(nowFn());
    const res = await runKubectl(['patch', 'deployment', name, '--type=strategic', '-p', patchJson]);
    if (res.code !== 0) {
      throw new HttpInputError(502, res.stderr || res.stdout || 'kubectl patch rollout restart failed.');
    }
    return { ok: true, kind: 'deploy', name, output: String(res.stdout || '').trim() };
  }

  return {
    restart,
    scale,
  };
}

module.exports = {
  DEFAULT_MAX_REPLICAS,
  WORKLOAD_MAX_REPLICAS,
  buildRolloutRestartPatch,
  createWorkloadsService,
  getMaxReplicasForWorkload,
};
