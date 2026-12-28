'use strict';

const assert = require('node:assert/strict');
const { PassThrough, Readable } = require('node:stream');
const test = require('node:test');

const {
  HttpInputError,
  buildKubectlRemoteCommand,
  isKubernetesResourceName,
  normalizeKubernetesWorkloadKind,
  quotePosixShellArgument,
  readJsonBody,
  verifyDestructiveConfirmation,
} = require('./http-security');

function requestBody(text, headers = {}) {
  const stream = Readable.from([Buffer.from(text)]);
  stream.headers = headers;
  return stream;
}

test('JSON body reader accepts objects and rejects malformed or oversized input', async () => {
  assert.deepEqual(await readJsonBody(requestBody('{"name":"gateway"}'), 64), { name: 'gateway' });
  await assert.rejects(readJsonBody(requestBody('{bad json'), 64), (error) => error instanceof HttpInputError && error.statusCode === 400);
  await assert.rejects(readJsonBody(requestBody('[]'), 64), (error) => error instanceof HttpInputError && error.statusCode === 400);
  await assert.rejects(
    readJsonBody(requestBody('', { 'content-length': '65' }), 64),
    (error) => error instanceof HttpInputError && error.statusCode === 413
  );
  await assert.rejects(
    readJsonBody(requestBody('{"value":"too large"}'), 8),
    (error) => error instanceof HttpInputError && error.statusCode === 413
  );

  const aborted = new PassThrough();
  aborted.headers = {};
  const abortedRead = readJsonBody(aborted, 64);
  aborted.emit('aborted');
  await assert.rejects(abortedRead, (error) => error instanceof HttpInputError && error.statusCode === 400);
  assert.doesNotThrow(() => aborted.emit('error', new Error('ECONNRESET after aborted')));
});

test('Kubernetes workload values are canonical and reject shell syntax', () => {
  assert.equal(isKubernetesResourceName('gateway'), true);
  assert.equal(isKubernetesResourceName('progress-postgres'), true);
  assert.equal(isKubernetesResourceName('gateway.v2'), true);
  assert.equal(isKubernetesResourceName('gateway;touch-pwned'), false);
  assert.equal(isKubernetesResourceName('gateway name'), false);
  assert.equal(isKubernetesResourceName('../gateway'), false);
  assert.equal(isKubernetesResourceName('gateway.-v2'), false);
  assert.equal(isKubernetesResourceName('Gateway'), false);
  assert.equal(normalizeKubernetesWorkloadKind('Deployment'), 'deploy');
  assert.equal(normalizeKubernetesWorkloadKind('StatefulSet'), 'sts');
  assert.equal(normalizeKubernetesWorkloadKind('pod'), null);
});

test('kubectl remote command quotes every remote-shell argument', () => {
  assert.equal(quotePosixShellArgument("a'b"), `'a'"'"'b'`);
  assert.equal(
    buildKubectlRemoteCommand('/home/user/config file', 'default', ['scale', 'deploy/gateway; touch /tmp/pwned #', '--replicas=1']),
    "KUBECONFIG='/home/user/config file' kubectl -n 'default' 'scale' 'deploy/gateway; touch /tmp/pwned #' '--replicas=1'"
  );
});

test('verifyDestructiveConfirmation requires exact target match', () => {
  assert.doesNotThrow(() => verifyDestructiveConfirmation('gateway', 'gateway'));
  assert.doesNotThrow(() => verifyDestructiveConfirmation('gateway', ' gateway '));
  assert.throws(() => verifyDestructiveConfirmation('gateway', ''), (e) => e instanceof HttpInputError && e.statusCode === 400);
  assert.throws(() => verifyDestructiveConfirmation('gateway', 'auth'), (e) => e instanceof HttpInputError && e.statusCode === 400);
});
