'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const { HttpInputError } = require('./http-security');
const {
  FIXED_AUTH_EXEC_ARGS,
  FIXED_PSQL_EXEC_ARGS,
  FIXED_REDIS_EXEC_ARGS,
  createDataExecService,
} = require('./data-exec');

test('data-exec uses only the 3 fixed kubectl exec commands and blocks gamelog access', async () => {
  const execCalls = [];
  const svc = createDataExecService({
    runKubectl: async (args, opts) => {
      execCalls.push({ args, stdinData: opts?.stdinData });
      const cmdPrefix = args.slice(0, 5).join(' ');
      if (cmdPrefix.includes('progress-postgres-0')) {
        return { code: 0, stdout: '[]', stderr: '' };
      }
      if (cmdPrefix.includes('deploy/redis')) {
        return { code: 0, stdout: 'OK\n', stderr: '' };
      }
      if (cmdPrefix.includes('deploy/auth')) {
        return { code: 0, stdout: JSON.stringify({ ok: true, rows: [], hasMore: false }), stderr: '' };
      }
      return { code: 1, stdout: '', stderr: 'unexpected' };
    },
  });

  await svc.sqlSchema();
  assert.deepEqual(execCalls[0].args, [...FIXED_PSQL_EXEC_ARGS]);

  // Blocks gamelog access, psql meta-commands (\!), and COPY ... PROGRAM
  for (const badSql of [
    'SELECT * FROM gamelog.events',
    '\\! ls',
    'SELECT 1 \\c gamelog',
    'SELECT 1; \\connect gamelog',
    "COPY t TO PROGRAM 'x'",
  ]) {
    await assert.rejects(
      () => svc.sqlRaw({ sql: badSql, confirmName: 'progress' }),
      (e) => e instanceof HttpInputError && (e.statusCode === 400 || e.statusCode === 403),
      `Expected sqlRaw to reject: ${badSql}`
    );
  }

  // Normal SELECT works without confirmation; non-SELECT requires 'progress'
  await svc.sqlRaw({ sql: 'SELECT 1' });
  await assert.rejects(
    () => svc.sqlRaw({ sql: 'UPDATE players SET score = 1' }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.sqlRaw({ sql: 'UPDATE players SET score = 1', confirmName: 'progress' });

  // Redis DEL and arbitrary commands require confirmation
  await assert.rejects(
    () => svc.redisDel({ key: 'session:1' }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
  await svc.redisSet({ key: 'session:1', value: 'v' });
  assert.deepEqual(execCalls.at(-1).args, [...FIXED_REDIS_EXEC_ARGS, '--raw']);

  await assert.rejects(
    () => svc.redisCommand({ args: ['FLUSHDB'] }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );

  // Auth delete requires confirmation
  await svc.authList({ search: '' });
  assert.deepEqual(execCalls.at(-1).args, [...FIXED_AUTH_EXEC_ARGS]);
  await assert.rejects(
    () => svc.authMutation({ action: 'delete', userId: 'u1', username: 'alice', version: '1' }),
    (e) => e instanceof HttpInputError && e.statusCode === 400
  );
});
