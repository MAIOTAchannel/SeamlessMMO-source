'use strict';

const MAX_CONTROL_PANEL_BODY_BYTES = 64 * 1024;

class HttpInputError extends Error {
  constructor(statusCode, message) {
    super(message);
    this.name = 'HttpInputError';
    this.statusCode = statusCode;
  }
}

function readJsonBody(req, maxBytes = MAX_CONTROL_PANEL_BODY_BYTES) {
  return new Promise((resolve, reject) => {
    const declaredLength = Number(req.headers?.['content-length']);
    if (Number.isFinite(declaredLength) && declaredLength > maxBytes) {
      req.once?.('error', () => {});
      req.resume?.();
      reject(new HttpInputError(413, `Request body exceeds ${maxBytes} bytes.`));
      return;
    }

    const chunks = [];
    let received = 0;
    let settled = false;

    const cleanup = () => {
      req.removeListener('data', onData);
      req.removeListener('end', onEnd);
      req.removeListener('error', onError);
      req.removeListener('aborted', onAborted);
    };
    const rejectOnce = (error) => {
      if (settled) return;
      settled = true;
      cleanup();
      req.once('error', () => {});
      req.resume?.();
      reject(error);
    };
    const onData = (chunk) => {
      const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
      received += buffer.length;
      if (received > maxBytes) {
        rejectOnce(new HttpInputError(413, `Request body exceeds ${maxBytes} bytes.`));
        return;
      }
      chunks.push(buffer);
    };
    const onEnd = () => {
      if (settled) return;
      settled = true;
      cleanup();
      const text = Buffer.concat(chunks).toString('utf8');
      if (!text) {
        resolve({});
        return;
      }
      try {
        const value = JSON.parse(text);
        if (value === null || Array.isArray(value) || typeof value !== 'object') {
          reject(new HttpInputError(400, 'Request body must be a JSON object.'));
          return;
        }
        resolve(value);
      } catch (error) {
        if (error instanceof HttpInputError) reject(error);
        else reject(new HttpInputError(400, 'Request body contains invalid JSON.'));
      }
    };
    const onError = (error) => rejectOnce(new HttpInputError(400, `Unable to read request body: ${error.message}`));
    const onAborted = () => rejectOnce(new HttpInputError(400, 'Request body was aborted.'));

    req.on('data', onData);
    req.on('end', onEnd);
    req.once('error', onError);
    req.once('aborted', onAborted);
  });
}

function isKubernetesResourceName(value) {
  const dnsLabel = /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/;
  return typeof value === 'string'
    && value.length >= 1
    && value.length <= 253
    && value.split('.').every((label) => label.length >= 1 && label.length <= 63 && dnsLabel.test(label));
}

function normalizeKubernetesWorkloadKind(value) {
  switch (String(value || '').toLowerCase()) {
    case 'deploy':
    case 'deployment':
      return 'deploy';
    case 'sts':
    case 'statefulset':
      return 'sts';
    default:
      return null;
  }
}

function quotePosixShellArgument(value) {
  return `'${String(value).replace(/'/g, `'"'"'`)}'`;
}

function buildKubectlRemoteCommand(kubeconfig, namespace, args) {
  if (!Array.isArray(args) || args.length === 0) throw new TypeError('kubectl args are required.');
  return `KUBECONFIG=${quotePosixShellArgument(kubeconfig)} kubectl -n ${quotePosixShellArgument(namespace)} ${args.map(quotePosixShellArgument).join(' ')}`;
}

function verifyDestructiveConfirmation(expectedTarget, providedConfirmation) {
  if (typeof expectedTarget !== 'string' || !expectedTarget) {
    throw new HttpInputError(400, 'Target name is required for confirmation.');
  }
  if (typeof providedConfirmation !== 'string' || providedConfirmation.trim() !== expectedTarget) {
    throw new HttpInputError(400, `Confirmation failed: enter "${expectedTarget}" to proceed.`);
  }
}

module.exports = {
  MAX_CONTROL_PANEL_BODY_BYTES,
  HttpInputError,
  buildKubectlRemoteCommand,
  isKubernetesResourceName,
  normalizeKubernetesWorkloadKind,
  quotePosixShellArgument,
  readJsonBody,
  verifyDestructiveConfirmation,
};
