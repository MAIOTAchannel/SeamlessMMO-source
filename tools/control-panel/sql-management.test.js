'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');

const { formatSqlConstraintError } = require('./data-exec');
const { SqlManagementError, createSqlManagement, sqlLiteral } = require('./sql-management');

const metadataRows = [
  { schema: 'public', table_name: 'players', name: 'tenant_id', type: 'bigint', nullable: 'NO', default: null, generated: false, primary_key: true, ordinal: 1 },
  { schema: 'public', table_name: 'players', name: 'player_id', type: 'bigint', nullable: 'NO', default: null, generated: false, primary_key: true, ordinal: 2 },
  { schema: 'public', table_name: 'players', name: 'display_name', type: 'text', nullable: 'YES', default: null, generated: false, primary_key: false, ordinal: 3 },
  { schema: 'public', table_name: 'players', name: 'score', type: 'integer', nullable: 'NO', default: '0', generated: false, primary_key: false, ordinal: 4 },
  { schema: 'public', table_name: 'players', name: 'computed_score', type: 'integer', nullable: 'YES', default: null, generated: true, primary_key: false, ordinal: 5 },
  { schema: 'public', table_name: 'players', name: 'balance', type: 'numeric', nullable: 'NO', default: '0', generated: false, primary_key: false, ordinal: 6 },
  { schema: 'public', table_name: 'players', name: 'settings', type: 'jsonb', nullable: 'YES', default: null, generated: false, primary_key: false, ordinal: 7 },
];

function management({ rows = [{ tenant_id: '9007199254740993', player_id: '7', display_name: 'Ada', score: 1, computed_score: 2, balance: '0', settings: null }], error, metadata = metadataRows } = {}) {
  const calls = [];
  const api = createSqlManagement({
    async executePsql(sql, asJson) {
      calls.push({ sql, asJson });
      if (sql.includes('FROM information_schema.columns')) return metadata;
      if (error) throw error;
      return asJson ? rows : JSON.stringify(rows);
    },
  });
  return { api, calls };
}

test('schema exposes allowlisted columns and a composite primary key', async () => {
  const { api } = management();
  const result = await api.schema({ table: 'public.players' });
  assert.deepEqual(result.primaryKey, ['tenant_id', 'player_id']);
  assert.deepEqual(result.columns.map((column) => column.name), ['tenant_id', 'player_id', 'display_name', 'score', 'computed_score', 'balance', 'settings']);
  assert.equal(result.columns[4].generated, true);
});

test('query bounds pages, escapes search values, and preserves bigint strings', async () => {
  const { api, calls } = management({ rows: [
    { tenant_id: '9007199254740993', player_id: '7', display_name: 'Ada', score: 1, computed_score: 2, balance: '9007199254740993.123456789', settings: 'null' },
    { tenant_id: '9007199254740994', player_id: '8', display_name: 'Grace', score: 2, computed_score: 3, balance: '2.0', settings: 'true' },
  ] });
  const result = await api.query({ table: 'public.players', limit: 1, offset: 3, search: "Ada%' OR 1=1 --" });
  assert.equal(result.hasMore, true);
  assert.equal(result.rows[0].tenant_id, '9007199254740993');
  assert.equal(result.rows[0].balance, '9007199254740993.123456789');
  assert.deepEqual(result.rows[0].settings, { mode: 'json', value: 'null' });
  const sql = calls.at(-1).sql;
  assert.match(sql, /ILIKE '%Ada\\%'' OR 1=1 --%' ESCAPE '\\'/);
  assert.match(sql, /--%' ESCAPE '\\'/);
  assert.match(sql, /"tenant_id"::text AS "tenant_id"/);
  assert.match(sql, /"balance"::text AS "balance"/);
  assert.match(sql, /"settings"::text AS "settings"/);
  assert.match(sql, /LIMIT 2 OFFSET 3/);
});

test('read-only JSON tables use ctid ordering instead of an unavailable JSON ordering operator', async () => {
  const { api, calls } = management({
    metadata: [{ schema: 'public', table_name: 'read_only', name: 'data', type: 'json', nullable: 'YES', default: null, generated: false, primary_key: false, ordinal: 1 }],
    rows: [{ data: '{"active":true}' }],
  });
  const result = await api.query({ table: 'public.read_only', limit: 1 });
  assert.deepEqual(result.rows, [{ data: { mode: 'json', value: '{"active":true}' } }]);
  assert.match(calls.at(-1).sql, /ORDER BY ctid LIMIT 2 OFFSET 0/);
  assert.doesNotMatch(calls.at(-1).sql, /ORDER BY "data"/);
});

test('insert keeps null, DEFAULT, and empty strings distinct', async () => {
  const { api, calls } = management();
  await api.mutation({
    table: 'public.players',
    action: 'insert',
    values: { tenant_id: '1', player_id: '2', display_name: '', score: { mode: 'default' } },
  });
  const sql = calls.at(-1).sql;
  assert.match(sql, /VALUES \('1', '2', '', DEFAULT\)/);
  await assert.rejects(
    api.mutation({ table: 'public.players', action: 'insert', values: { tenant_id: '1', player_id: '2', score: null } }),
    (error) => error instanceof SqlManagementError && error.statusCode === 400
  );
});

test('mutations require a complete composite primary key and protect generated columns', async () => {
  const { api } = management();
  await assert.rejects(
    api.mutation({ table: 'public.players', action: 'update', key: { tenant_id: '1' }, values: { score: 3 } }),
    (error) => error instanceof SqlManagementError && error.statusCode === 400
  );
  await assert.rejects(
    api.mutation({ table: 'public.players', action: 'update', key: { tenant_id: '1', player_id: '2' }, values: { computed_score: 3 } }),
    (error) => error instanceof SqlManagementError && error.statusCode === 400
  );
});

test('updates include original values and report stale rows as conflicts', async () => {
  const { api, calls } = management({ rows: [] });
  await assert.rejects(
    api.mutation({
      table: 'public.players', action: 'update',
      key: { tenant_id: '1', player_id: '2' }, values: { score: 4 },
      original: { tenant_id: '1', player_id: '2', display_name: 'Ada', score: 3, computed_score: 6, balance: '3.0', settings: { mode: 'json', value: 'false' } },
    }),
    (error) => error instanceof SqlManagementError && error.statusCode === 409
  );
  assert.match(calls.at(-1).sql, /"score" = '3'/);
  assert.match(calls.at(-1).sql, /"settings"::jsonb = 'false'::jsonb/);
});

test('update and delete require a complete original row for optimistic concurrency', async () => {
  const { api } = management();
  await assert.rejects(
    api.mutation({ table: 'public.players', action: 'update', key: { tenant_id: '1', player_id: '2' }, values: { score: 3 } }),
    (error) => error instanceof SqlManagementError && error.statusCode === 400
  );
  await assert.rejects(
    api.mutation({ table: 'public.players', action: 'delete', key: { tenant_id: '1', player_id: '2' }, original: { score: 3 } }),
    (error) => error instanceof SqlManagementError && error.statusCode === 400
  );
});

test('unsafe table references are rejected before SQL execution', async () => {
  const { api, calls } = management();
  await assert.rejects(api.schema({ table: 'players; DROP TABLE players' }), SqlManagementError);
  assert.equal(calls.length, 0);
});

test('SQL literals reject actual NUL bytes without rejecting a visible backslash and zero', () => {
  assert.equal(sqlLiteral('backslash\\0'), "'backslash\\0'");
  assert.throws(() => sqlLiteral('actual\0nul'), SqlManagementError);
});

test('SQL constraint errors use actionable Japanese messages without database details', () => {
  const cases = [
    ['ERROR: duplicate key value violates unique constraint "items_pkey" DETAIL: Key (id)=(private-value) already exists.', 409, '同じキーまたは一意項目の値を持つ行が既にあります。値を変更して再度保存してください。'],
    ['ERROR: insert or update on table "items" violates foreign key constraint "items_owner_fkey" DETAIL: Key (owner_id)=(private-value) is not present.', 409, '関連する行が存在しないため保存できません。先に関連データを追加するか、関連項目を変更してください。'],
    ['ERROR: update or delete on table "owners" violates foreign key constraint "items_owner_fkey" on table "items" DETAIL: Key (id)=(private-value) is still referenced.', 409, 'この行は別のデータから参照されています。先に関連する行を削除するか、参照を変更してください。'],
    ['ERROR: null value in column "name" of relation "items" violates not-null constraint DETAIL: Failing row contains (private-value).', 400, '必須項目を入力してから保存してください。'],
    ['ERROR: new row for relation "items" violates check constraint "items_quantity_check" DETAIL: Failing row contains (private-value).', 400, '値が制約に合いません。入力値を確認してください。'],
    ['ERROR: invalid input syntax for type integer: "private-value"', 400, '値の形式または範囲が項目の型に合いません。入力値を確認してください。'],
  ];
  for (const [message, statusCode, expected] of cases) {
    const result = formatSqlConstraintError(new Error(message));
    assert.equal(result.statusCode, statusCode);
    assert.equal(result.message, expected);
    assert.doesNotMatch(result.message, /private-value|items_pkey|owner_id/);
  }
  const unknown = formatSqlConstraintError(new Error('unexpected database error'));
  assert.equal(unknown.statusCode, 500);
  assert.equal(unknown.message, 'SQL operation failed.');
});
