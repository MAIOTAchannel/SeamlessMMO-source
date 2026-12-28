'use strict';

const DEFAULT_SCAN_COUNT = 100;
const MAX_SCAN_COUNT = 250;
const DEFAULT_SCAN_LIMIT = 500;
const MAX_SCAN_LIMIT = 1000;
const DEFAULT_MAX_SCAN_ITERATIONS = 20;

function requireRedisText(value, name) {
  if (typeof value !== 'string') {
    throw new TypeError(`${name} must be a string`);
  }
  return value;
}

function normalizePositiveInteger(value, fallback, maximum, name) {
  if (value === undefined || value === null || value === '') return fallback;
  if (!Number.isInteger(value) || value < 1 || value > maximum) {
    throw new RangeError(`${name} must be an integer between 1 and ${maximum}`);
  }
  return value;
}

function normalizeRedisCursor(cursor) {
  const value = String(cursor);
  if (!/^(?:0|[1-9][0-9]*)$/.test(value)) {
    throw new RangeError('cursor must be an unsigned decimal integer');
  }
  return value;
}

function encodeRedisArgument(value) {
  const text = requireRedisText(value, 'Redis argument');
  let encoded = '';

  for (const character of text) {
    const codePoint = character.codePointAt(0);
    if (character === '\\') {
      encoded += '\\\\';
    } else if (character === '"') {
      encoded += '\\"';
    } else if (character === '\n') {
      encoded += '\\n';
    } else if (character === '\r') {
      encoded += '\\r';
    } else if (character === '\t') {
      encoded += '\\t';
    } else if (codePoint <= 0x1f || (codePoint >= 0x7f && codePoint <= 0x9f)) {
      for (const byte of Buffer.from(character, 'utf8')) {
        encoded += `\\x${byte.toString(16).padStart(2, '0')}`;
      }
    } else {
      encoded += character;
    }
  }

  return `"${encoded}"`;
}

function encodeRedisCommand(args) {
  if (!Array.isArray(args) || args.length === 0) {
    throw new TypeError('Redis command requires at least one argument');
  }
  return `${args.map((argument) => encodeRedisArgument(argument)).join(' ')}\n`;
}

function buildRedisGetCommand(key) {
  return encodeRedisCommand(['GET', requireRedisText(key, 'key')]);
}

function buildRedisTypeCommand(key) {
  return encodeRedisCommand(['TYPE', requireRedisText(key, 'key')]);
}

function buildRedisTtlCommand(key) {
  return encodeRedisCommand(['TTL', requireRedisText(key, 'key')]);
}

function buildRedisHGetAllCommand(key) {
  return encodeRedisCommand(['HGETALL', requireRedisText(key, 'key')]);
}

function buildRedisSMembersCommand(key) {
  return encodeRedisCommand(['SMEMBERS', requireRedisText(key, 'key')]);
}

function buildRedisLRangeCommand(key, start = 0, stop = 99) {
  if (!Number.isInteger(start) || !Number.isInteger(stop)) {
    throw new TypeError('list range bounds must be integers');
  }
  return encodeRedisCommand(['LRANGE', requireRedisText(key, 'key'), String(start), String(stop)]);
}

function buildRedisSetCommand(key, value, options = {}) {
  const normalizedKey = requireRedisText(key, 'key');
  const normalizedValue = requireRedisText(value, 'value');
  const expirySeconds = options.expirySeconds;
  if (expirySeconds === undefined || expirySeconds === null || expirySeconds === '') {
    return encodeRedisCommand(['SET', normalizedKey, normalizedValue, 'KEEPTTL']);
  }
  const normalizedExpiry = normalizePositiveInteger(expirySeconds, null, 2147483647, 'expirySeconds');
  return encodeRedisCommand(['SET', normalizedKey, normalizedValue, 'EX', String(normalizedExpiry)]);
}

function buildRedisHSetCommand(key, field, value) {
  return encodeRedisCommand([
    'HSET',
    requireRedisText(key, 'key'),
    requireRedisText(field, 'field'),
    requireRedisText(value, 'value'),
  ]);
}

function buildRedisDelCommand(key) {
  return encodeRedisCommand(['DEL', requireRedisText(key, 'key')]);
}

function buildRedisScanCommand(cursor, pattern = '*', count = DEFAULT_SCAN_COUNT) {
  const normalizedCursor = normalizeRedisCursor(cursor);
  const normalizedPattern = requireRedisText(pattern, 'pattern');
  const normalizedCount = normalizePositiveInteger(count, DEFAULT_SCAN_COUNT, MAX_SCAN_COUNT, 'scan count');
  return encodeRedisCommand(['SCAN', normalizedCursor, 'MATCH', normalizedPattern, 'COUNT', String(normalizedCount)]);
}

function parseRedisScanOutput(output) {
  const text = String(output).trim();
  if (text.startsWith('[')) {
    let parsed;
    try {
      parsed = JSON.parse(text);
    } catch {
      throw new Error('Redis SCAN returned invalid JSON');
    }
    if (!Array.isArray(parsed) || parsed.length !== 2 || !Array.isArray(parsed[1])) {
      throw new Error('Redis SCAN returned an invalid JSON response');
    }
    const cursor = String(parsed[0]);
    if (!/^(?:0|[1-9][0-9]*)$/.test(cursor) || !parsed[1].every((key) => typeof key === 'string')) {
      throw new Error('Redis SCAN returned an invalid cursor or key');
    }
    return { cursor, keys: parsed[1] };
  }

  const lines = text.replace(/\r\n/g, '\n').split('\n');
  const cursor = (lines.shift() || '').trim();
  if (!/^(?:0|[1-9][0-9]*)$/.test(cursor)) {
    throw new Error('Redis SCAN returned an invalid cursor');
  }
  return { cursor, keys: lines.filter((key) => key.length > 0) };
}

async function scanRedisKeys(executeRedis, pattern = '*', options = {}) {
  if (typeof executeRedis !== 'function') {
    throw new TypeError('executeRedis must be a function');
  }

  const count = normalizePositiveInteger(options.count, DEFAULT_SCAN_COUNT, MAX_SCAN_COUNT, 'scan count');
  const limit = normalizePositiveInteger(options.limit, DEFAULT_SCAN_LIMIT, MAX_SCAN_LIMIT, 'scan limit');
  const maxIterations = normalizePositiveInteger(
    options.maxIterations,
    DEFAULT_MAX_SCAN_ITERATIONS,
    DEFAULT_MAX_SCAN_ITERATIONS,
    'max scan iterations'
  );
  const keys = [];
  const seen = new Set();
  let cursor = '0';

  for (let iteration = 0; iteration < maxIterations; iteration += 1) {
    const output = await executeRedis(buildRedisScanCommand(cursor, pattern, count), { json: true });
    const page = parseRedisScanOutput(output);
    cursor = page.cursor;
    for (const key of page.keys) {
      if (seen.has(key)) continue;
      seen.add(key);
      keys.push(key);
      if (keys.length === limit) {
        return { keys, count: keys.length, cursor, hasMore: true, truncated: true };
      }
    }
    if (cursor === '0') return { keys, count: keys.length, cursor, hasMore: false, truncated: false };
  }

  return { keys, count: keys.length, cursor, hasMore: cursor !== '0', truncated: cursor !== '0' };
}

module.exports = {
  DEFAULT_SCAN_COUNT,
  DEFAULT_SCAN_LIMIT,
  MAX_SCAN_COUNT,
  MAX_SCAN_LIMIT,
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
  encodeRedisArgument,
  encodeRedisCommand,
  parseRedisScanOutput,
  scanRedisKeys,
};
