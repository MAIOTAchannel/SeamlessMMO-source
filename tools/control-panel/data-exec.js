'use strict';

const { HttpInputError, verifyDestructiveConfirmation } = require('./http-security');
const { createSqlManagement, SqlManagementError } = require('./sql-management');
const { createAuthManagement, AuthManagementError } = require('./auth-management');
const {
  buildRedisDelCommand,
  buildRedisGetCommand,
  buildRedisHGetAllCommand,
  buildRedisHSetCommand,
  buildRedisLRangeCommand,
  buildRedisSMembersCommand,
  buildRedisSetCommand,
  buildRedisTtlCommand,
  buildRedisTypeCommand,
  encodeRedisCommand,
  scanRedisKeys,
} = require('./redis-management');

// §4.5 の固定 3 コマンド（Pod / DB 名を固定し、gamelog へは接続させない）
const FIXED_PSQL_EXEC_ARGS = Object.freeze([
  'exec', '-i', 'progress-postgres-0', '--', 'psql', '-U', 'progress', '-d', 'progress',
  '-X', '-q', '-t', '-A', '-v', 'ON_ERROR_STOP=1',
]);
const FIXED_REDIS_EXEC_ARGS = Object.freeze([
  'exec', '-i', 'deploy/redis', '--', 'redis-cli',
]);
const FIXED_AUTH_EXEC_ARGS = Object.freeze([
  'exec', '-i', 'deploy/auth', '--', 'dotnet', '/app/AuthServer.dll', '--control-panel-users',
]);

function assertSafeProgressSql(sqlText) {
  const text = String(sqlText || '');
  if (/^\s*\\c(?:onnect)?\b/im.test(text) || /\bgamelog\s*\./i.test(text)) {
    throw new HttpInputError(403, 'Access to gamelog database is forbidden.');
  }
}

function isSelectOnlySql(sqlText) {
  const stripped = String(sqlText || '')
    .replace(/--.*$/gm, '')
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .trim();
  if (!stripped || stripped.includes(';')) {
    return false;
  }
  return /^(?:SELECT|WITH)\b/i.test(stripped);
}

function formatSqlConstraintError(error) {
  const message = String(error?.message || error || '');
  if (/duplicate key value violates unique constraint/i.test(message)) {
    return { statusCode: 409, message: '同じキーまたは一意項目の値を持つ行が既にあります。値を変更して再度保存してください。' };
  }
  if (/violates foreign key constraint/i.test(message)) {
    if (/is still referenced/i.test(message)) {
      return { statusCode: 409, message: 'この行は別のデータから参照されています。先に関連する行を削除するか、参照を変更してください。' };
    }
    return { statusCode: 409, message: '関連する行が存在しないため保存できません。先に関連データを追加するか、関連項目を変更してください。' };
  }
  if (/violates not-null constraint/i.test(message)) {
    return { statusCode: 400, message: '必須項目を入力してから保存してください。' };
  }
  if (/violates check constraint/i.test(message)) {
    return { statusCode: 400, message: '値が制約に合いません。入力値を確認してください。' };
  }
  if (/invalid input syntax/i.test(message)) {
    return { statusCode: 400, message: '値の形式または範囲が項目の型に合いません。入力値を確認してください。' };
  }
  return { statusCode: 500, message: 'SQL operation failed.' };
}

function createDataExecService({ runKubectl }) {
  if (typeof runKubectl !== 'function') {
    throw new TypeError('runKubectl is required.');
  }

  async function executePsql(sql, expectJson = false) {
    assertSafeProgressSql(sql);
    const res = await runKubectl([...FIXED_PSQL_EXEC_ARGS], { stdinData: `${sql}\n` });
    if (res.code !== 0) {
      const formatted = formatSqlConstraintError(res.stderr || 'PostgreSQL query failed.');
      throw new SqlManagementError(formatted.statusCode, formatted.message);
    }
    if (expectJson) {
      return JSON.parse(String(res.stdout || '[]'));
    }
    return res.stdout;
  }

  const sqlManager = createSqlManagement({ executePsql });

  async function executeRedisRaw(commandLine, { json = false } = {}) {
    const args = json ? [...FIXED_REDIS_EXEC_ARGS, '--json'] : [...FIXED_REDIS_EXEC_ARGS, '--raw'];
    const res = await runKubectl(args, { stdinData: commandLine });
    if (res.code !== 0) {
      throw new HttpInputError(502, res.stderr || 'Redis command failed.');
    }
    return res.stdout;
  }

  const authManager = createAuthManagement({
    async execute(payload) {
      const res = await runKubectl([...FIXED_AUTH_EXEC_ARGS], {
        stdinData: `${JSON.stringify(payload)}\n`,
      });
      if (res.code !== 0 && !res.stdout) {
        return { ok: false, status: 503, error: res.stderr || 'Auth management CLI failed.' };
      }
      try {
        return JSON.parse(res.stdout || '{}');
      } catch {
        return { ok: false, status: 500, error: 'Invalid response from Auth CLI.' };
      }
    },
  });

  async function sqlSchema(params = {}) {
    if (params && typeof params.table === 'string' && params.table.trim()) {
      return sqlManager.schema({ table: params.table.trim() });
    }
    const tables = await executePsql(
      "SELECT coalesce(json_agg(t), '[]'::json)::text FROM (SELECT table_schema AS schema, table_name AS name FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema') AND table_type = 'BASE TABLE' ORDER BY table_schema, table_name) t",
      true
    );
    return { ok: true, tables: Array.isArray(tables) ? tables : [] };
  }

  async function sqlQuery(params) {
    return sqlManager.query(params);
  }

  async function sqlMutation(params) {
    if (params?.action === 'delete') {
      verifyDestructiveConfirmation(String(params.table || ''), params.confirmName);
    }
    return sqlManager.mutation(params);
  }

  async function sqlRaw({ sql, confirmName }) {
    if (typeof sql !== 'string' || !sql.trim()) {
      throw new HttpInputError(400, 'SQL statement is required.');
    }
    if (sql.includes('\\')) {
      throw new HttpInputError(400, 'Backslash characters are not allowed in direct SQL.');
    }
    if (/\bCOPY\b[\s\S]*\bPROGRAM\b/i.test(sql)) {
      throw new HttpInputError(403, 'COPY PROGRAM is forbidden.');
    }
    assertSafeProgressSql(sql);
    if (!isSelectOnlySql(sql)) {
      verifyDestructiveConfirmation('progress', confirmName);
    }
    const output = await executePsql(sql);
    return { ok: true, output };
  }

  async function redisScan({ pattern = '*', cursor = '0', count, limit }) {
    return scanRedisKeys(executeRedisRaw, { pattern, cursor, count, limit });
  }

  async function redisGet({ key }) {
    const typeOut = (await executeRedisRaw(buildRedisTypeCommand(key))).trim();
    const ttlOut = (await executeRedisRaw(buildRedisTtlCommand(key))).trim();
    let value = null;
    if (typeOut === 'string') {
      value = await executeRedisRaw(buildRedisGetCommand(key));
    } else if (typeOut === 'hash') {
      value = await executeRedisRaw(buildRedisHGetAllCommand(key));
    } else if (typeOut === 'set') {
      value = await executeRedisRaw(buildRedisSMembersCommand(key));
    } else if (typeOut === 'list') {
      value = await executeRedisRaw(buildRedisLRangeCommand(key, 0, 99));
    }
    return { ok: true, key, type: typeOut, ttl: Number(ttlOut), value };
  }

  async function redisSet({ key, value, field, expirySeconds }) {
    const cmd = typeof field === 'string' && field.length > 0
      ? buildRedisHSetCommand(key, field, value)
      : buildRedisSetCommand(key, value, { expirySeconds });
    const output = await executeRedisRaw(cmd);
    return { ok: true, key, output: output.trim() };
  }

  async function redisDel({ key, confirmName }) {
    verifyDestructiveConfirmation(String(key || ''), confirmName);
    const output = await executeRedisRaw(buildRedisDelCommand(key));
    return { ok: true, key, deleted: Number(output.trim()) };
  }

  async function redisCommand({ args, confirmName }) {
    if (!Array.isArray(args) || args.length === 0) {
      throw new HttpInputError(400, 'Redis command arguments are required.');
    }
    verifyDestructiveConfirmation('redis', confirmName);
    const output = await executeRedisRaw(encodeRedisCommand(args));
    return { ok: true, output };
  }

  async function authList(params) {
    return authManager.list(params);
  }

  async function authMutation(params) {
    if (params?.action === 'delete') {
      const expected = String(params.username || params.userId || '');
      verifyDestructiveConfirmation(expected, params.confirmName);
    }
    return authManager.mutation(params);
  }

  return {
    authList,
    authMutation,
    redisCommand,
    redisDel,
    redisGet,
    redisScan,
    redisSet,
    sqlMutation,
    sqlQuery,
    sqlRaw,
    sqlSchema,
  };
}

module.exports = {
  AuthManagementError,
  FIXED_AUTH_EXEC_ARGS,
  FIXED_PSQL_EXEC_ARGS,
  FIXED_REDIS_EXEC_ARGS,
  SqlManagementError,
  assertSafeProgressSql,
  createDataExecService,
  formatSqlConstraintError,
  isSelectOnlySql,
};
