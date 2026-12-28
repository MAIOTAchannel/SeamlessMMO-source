'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const { buildBatchRemoteScript, parseBatchOutput } = require('../k3s-batch');

test('several kubectl commands run in one SSH script and are split by marker', () => {
  const { script, marker } = buildBatchRemoteScript(["kubectl 'get' 'pods'", "kubectl 'top' 'pods'"], 'abc123');
  assert.equal(marker, '__CP_BATCH_abc123__');
  const backslashN = String.fromCharCode(92) + 'n';
  assert.equal(
    script,
    `kubectl 'get' 'pods' 2>/dev/null; rc=$?; printf '${backslashN}__CP_BATCH_abc123__ 0 %s${backslashN}' "$rc"; `
      + `kubectl 'top' 'pods' 2>/dev/null; rc=$?; printf '${backslashN}__CP_BATCH_abc123__ 1 %s${backslashN}' "$rc"`
  );
  const output = '{"items":[]}\n\n__CP_BATCH_abc123__ 0 0\nNAME CPU\n\n__CP_BATCH_abc123__ 1 1\n';
  const results = parseBatchOutput(output, marker, 2);
  assert.deepEqual(results[0], { code: 0, stdout: '{"items":[]}\n' });
  assert.deepEqual(results[1], { code: 1, stdout: 'NAME CPU\n' });
});

test('commands without a marker (SSH dropped) are reported as failed', () => {
  const results = parseBatchOutput('partial output', '__CP_BATCH_x__', 3);
  assert.deepEqual(results.map((r) => r.code), [-1, -1, -1]);
});
