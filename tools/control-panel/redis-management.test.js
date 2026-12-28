'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const {
  buildRedisDelCommand,
  buildRedisGetCommand,
  buildRedisHGetAllCommand,
  buildRedisHSetCommand,
  buildRedisLRangeCommand,
  buildRedisSMembersCommand,
  buildRedisScanCommand,
  buildRedisSetCommand,
  buildRedisTtlCommand,
  buildRedisTypeCommand,
  encodeRedisCommand,
  parseRedisScanOutput,
  scanRedisKeys,
} = require('./redis-management');

test('Redis command encoder quotes every argument and cannot add an input line', () => {
  const hostileKey = 'player" ' + String.fromCharCode(10) + 'DEL other-key' + String.fromCharCode(13) + String.fromCharCode(10);
  const hostileValue = 'value' + String.fromCharCode(10) + 'SET injected value' + String.fromCharCode(9) + String.fromCharCode(0);
  const command = encodeRedisCommand(['SET', hostileKey, hostileValue]);

  assert.equal(command, '"SET" "player\\\" \\nDEL other-key\\r\\n" "value\\nSET injected value\\t\\x00"\n');
  assert.equal(command.split('\n').length, 2, 'only the command terminator may be a real newline');
  assert.match(command, /^"SET" /);
  assert.doesNotMatch(command, /\nDEL other-key/);
  assert.doesNotMatch(command, /\nSET injected/);
});

test('Redis command builders retain TTL by default and accept an explicit expiry for a new value', () => {
  assert.equal(buildRedisSetCommand('session:1', 'next'), '"SET" "session:1" "next" "KEEPTTL"\n');
  assert.equal(buildRedisSetCommand('session:1', 'fresh', { expirySeconds: 90 }), '"SET" "session:1" "fresh" "EX" "90"\n');
  assert.throws(() => buildRedisSetCommand('session:1', 'bad', { expirySeconds: 0 }), /expirySeconds/);
  assert.equal(buildRedisHSetCommand('hash key', 'field\"name', 'two\\lines'), '"HSET" "hash key" "field\\\"name" "two\\\\lines"\n');
  assert.equal(buildRedisDelCommand('gone\nnow'), '"DEL" "gone\\nnow"\n');
  assert.equal(buildRedisGetCommand('key with spaces'), '"GET" "key with spaces"\n');
  assert.equal(buildRedisTypeCommand('typed'), '"TYPE" "typed"\n');
  assert.equal(buildRedisTtlCommand('expiring'), '"TTL" "expiring"\n');
  assert.equal(buildRedisHGetAllCommand('hash'), '"HGETALL" "hash"\n');
  assert.equal(buildRedisSMembersCommand('set'), '"SMEMBERS" "set"\n');
  assert.equal(buildRedisLRangeCommand('events', 0, 99), '"LRANGE" "events" "0" "99"\n');
});

test('Redis SCAN helpers use quoted bounded requests and keep the Explorer keys/count result shape', async () => {
  assert.equal(buildRedisScanCommand('42', 'cp-*', 25), '"SCAN" "42" "MATCH" "cp-*" "COUNT" "25"\n');
  assert.deepEqual(parseRedisScanOutput('["7",["alpha","beta\\nwith newline"]]'), {
    cursor: '7',
    keys: ['alpha', 'beta\nwith newline'],
  });
  assert.deepEqual(parseRedisScanOutput('7\r\nalpha\r\nbeta\r\n'), { cursor: '7', keys: ['alpha', 'beta'] });
  assert.throws(() => parseRedisScanOutput('not-a-cursor\nalpha'), /invalid cursor/);

  const requests = [];
  const pages = new Map([
    ['0', '["9",["alpha","beta"]]'],
    ['9', '["0",["beta","gamma"]]'],
  ]);
  const result = await scanRedisKeys(async (command, options) => {
    requests.push(command);
    assert.deepEqual(options, { json: true });
    const match = command.match(/^"SCAN" "([0-9]+)"/);
    return pages.get(match[1]);
  }, 'safe-*', { count: 2, limit: 10 });

  assert.deepEqual(result, {
    keys: ['alpha', 'beta', 'gamma'],
    count: 3,
    cursor: '0',
    hasMore: false,
    truncated: false,
  });
  assert.equal(requests.length, 2);
  assert.match(requests[0], /"MATCH" "safe-\*" "COUNT" "2"/);
});

test('Redis SCAN stops at its key limit without fetching another cursor page', async () => {
  let calls = 0;
  const result = await scanRedisKeys(async () => {
    calls += 1;
    return '5\na\nb\nc\n';
  }, '*', { limit: 2 });

  assert.deepEqual(result, {
    keys: ['a', 'b'],
    count: 2,
    cursor: '5',
    hasMore: true,
    truncated: true,
  });
  assert.equal(calls, 1);
});
