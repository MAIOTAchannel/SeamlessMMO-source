'use strict';

class AuthManagementError extends Error {
  constructor(statusCode, message) {
    super(message);
    this.name = 'AuthManagementError';
    this.statusCode = statusCode;
  }
}

function integer(value, fallback, min, max) {
  if (value === null || value === undefined || value === '') return fallback;
  const number = Number(value);
  if (!Number.isInteger(number) || number < min || number > max) throw new AuthManagementError(400, '要求を確認してください。');
  return number;
}

function text(value, max, label, required = false) {
  if (value === undefined || value === null) {
    if (!required) return undefined;
    throw new AuthManagementError(400, `${label} を確認してください。`);
  }
  if (typeof value !== 'string' || !value || value.length > max || value.includes('\0')) throw new AuthManagementError(400, `${label} を確認してください。`);
  return value;
}

function searchText(value) {
  if (typeof value !== 'string' || value.length > 128 || value.includes('\0')) throw new AuthManagementError(400, '検索条件 を確認してください。');
  return value;
}

function checked(result) {
  if (!result || typeof result !== 'object' || typeof result.ok !== 'boolean') throw new AuthManagementError(500, 'アカウント操作に失敗しました。');
  if (!result.ok) {
    const statusCode = [400, 409, 503].includes(result.status) ? result.status : 500;
    throw new AuthManagementError(statusCode, typeof result.error === 'string' ? result.error : 'アカウント操作に失敗しました。');
  }
  return result;
}

function createAuthManagement({ execute }) {
  if (typeof execute !== 'function') throw new TypeError('execute is required.');
  return {
    async list({ search, limit, offset } = {}) {
      const result = checked(await execute({
        action: 'list',
        search: search == null ? '' : searchText(search),
        limit: integer(limit, 50, 1, 100),
        offset: integer(offset, 0, 0, 1000000),
      }));
      if (!Array.isArray(result.rows) || typeof result.hasMore !== 'boolean') throw new AuthManagementError(500, 'アカウント操作に失敗しました。');
      return { ok: true, rows: result.rows, hasMore: result.hasMore };
    },
    async mutation({ action, userId, username, password, version }) {
      if (!['create', 'update', 'delete'].includes(action)) throw new AuthManagementError(400, '操作を確認してください。');
      const request = { action };
      if (action === 'create') {
        request.username = text(username, 32, 'ユーザー名', true);
        request.password = text(password, 65536, 'パスワード', true);
      } else {
        request.userId = text(userId, 128, 'ユーザーID', true);
        request.version = text(version, 32, '表示情報', true);
        if (action === 'update') {
          request.username = text(username, 32, 'ユーザー名', true);
          const nextPassword = text(password, 65536, 'パスワード');
          if (nextPassword !== undefined) request.password = nextPassword;
        }
      }
      return checked(await execute(request));
    },
  };
}

module.exports = { AuthManagementError, createAuthManagement };
