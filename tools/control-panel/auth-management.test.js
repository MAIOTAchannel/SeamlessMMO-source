'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const { AuthManagementError, createAuthManagement } = require('./auth-management');

test('auth management forwards only safe structured requests and preserves conflict status', async () => {
  const calls = [];
  const api = createAuthManagement({
    execute: async (request) => {
      calls.push(request);
      return request.action === 'list'
        ? { ok: true, rows: [], hasMore: false }
        : { ok: true, changed: 1, row: { userId: 'u', username: 'user', createdAtUtc: 'x', lastLoginUtc: null, version: '1' } };
    },
  });
  await api.list({ search: 'user', limit: '10', offset: '0' });
  await api.list({ search: '', limit: '10', offset: '0' });
  await api.mutation({ action: 'create', username: 'user', password: 'password-1' });
  assert.deepEqual(calls[0], { action: 'list', search: 'user', limit: 10, offset: 0 });
  assert.deepEqual(calls[1], { action: 'list', search: '', limit: 10, offset: 0 });
  assert.deepEqual(calls[2], { action: 'create', username: 'user', password: 'password-1' });
  assert.equal(calls[1].action, 'list');
  const conflict = createAuthManagement({ execute: async () => ({ ok: false, status: 409, error: 'safe conflict' }) });
  await assert.rejects(
    conflict.mutation({ action: 'delete', userId: 'u', version: '1' }),
    (error) => error instanceof AuthManagementError && error.statusCode === 409 && error.message === 'safe conflict'
  );
});
