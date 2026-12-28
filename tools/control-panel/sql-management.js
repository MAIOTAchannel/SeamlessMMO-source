'use strict';

class SqlManagementError extends Error {
  constructor(statusCode, message) {
    super(message);
    this.name = 'SqlManagementError';
    this.statusCode = statusCode;
  }
}

function sqlIdentifier(value) {
  return `"${String(value).replace(/"/g, '""')}"`;
}

function sqlLiteral(value) {
  const text = String(value);
  if (text.includes('\0')) throw new SqlManagementError(400, 'SQL values cannot contain NUL characters.');
  return `'${text.replace(/'/g, "''")}'`;
}

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isDefaultValue(value) {
  return isPlainObject(value) && Object.keys(value).length === 1 && value.mode === 'default';
}

function parseTableReference(table) {
  if (typeof table !== 'string' || table.length === 0 || table.length > 256 || /[\u0000-\u001F\u007F]/.test(table)) {
    throw new SqlManagementError(400, 'table is required.');
  }
  const parts = table.split('.');
  if (parts.length > 2 || parts.some((part) => !/^[A-Za-z_][A-Za-z0-9_$]*$/.test(part))) {
    throw new SqlManagementError(400, 'table must be a table name or schema.table.');
  }
  return parts.length === 2 ? { schema: parts[0], name: parts[1] } : { schema: null, name: parts[0] };
}

function normalizeLimit(value) {
  if (value === null || value === undefined || value === '') return 50;
  const limit = Number(value);
  if (!Number.isInteger(limit) || limit < 1 || limit > 200) {
    throw new SqlManagementError(400, 'limit must be an integer between 1 and 200.');
  }
  return limit;
}

function normalizeOffset(value) {
  if (value === null || value === undefined || value === '') return 0;
  const offset = Number(value);
  if (!Number.isInteger(offset) || offset < 0 || offset > 1000000) {
    throw new SqlManagementError(400, 'offset must be a non-negative integer.');
  }
  return offset;
}

function normalizeSearch(value) {
  if (value === null || value === undefined || value === '') return '';
  if (typeof value !== 'string' || value.length > 256 || /[\u0000-\u001F\u007F]/.test(value)) {
    throw new SqlManagementError(400, 'search must be a string no longer than 256 characters.');
  }
  return value;
}

function canonicalTableName(metadata) {
  return `${metadata.schema}.${metadata.name}`;
}

function toBoolean(value) {
  return value === true || value === 'YES' || value === 'yes' || value === 'true';
}

function normalizeColumns(rows) {
  if (!Array.isArray(rows) || rows.length === 0) throw new SqlManagementError(404, 'Unknown table.');
  const columns = rows.map((row) => ({
    name: String(row.name),
    type: String(row.type),
    nullable: toBoolean(row.nullable),
    default: row.default === null || row.default === undefined ? null : String(row.default),
    generated: toBoolean(row.generated),
    primaryKey: toBoolean(row.primary_key),
    ordinal: Number(row.ordinal),
  }));
  const names = new Set();
  for (const column of columns) {
    if (!column.name || names.has(column.name)) throw new SqlManagementError(500, 'Invalid table metadata.');
    names.add(column.name);
  }
  return columns.sort((a, b) => a.ordinal - b.ordinal);
}

function publicColumn(column) {
  return {
    name: column.name,
    type: column.type,
    nullable: column.nullable,
    default: column.default,
    generated: column.generated,
    primaryKey: column.primaryKey,
  };
}

function isLosslessNumberColumn(column) {
  return ['bigint', 'numeric', 'decimal'].includes(column.type.toLowerCase());
}

function isJsonColumn(column) {
  return column.type.toLowerCase() === 'json' || column.type.toLowerCase() === 'jsonb';
}

function selectColumns(columns, source = null) {
  return columns.map((column) => {
    const name = sqlIdentifier(column.name);
    const reference = source ? `${source}.${name}` : name;
    return isLosslessNumberColumn(column) || isJsonColumn(column) ? `${reference}::text AS ${name}` : reference;
  }).join(', ');
}

function qualifiedTable(metadata) {
  return `${sqlIdentifier(metadata.schema)}.${sqlIdentifier(metadata.name)}`;
}

function normalizeReturnedRows(rows, metadata) {
  if (!Array.isArray(rows)) return [];
  const jsonColumns = metadata.columns.filter(isJsonColumn);
  if (jsonColumns.length === 0) return rows;
  return rows.map((row) => {
    if (!isPlainObject(row)) return row;
    const normalized = { ...row };
    for (const column of jsonColumns) {
      if (normalized[column.name] !== null && normalized[column.name] !== undefined) {
        normalized[column.name] = { mode: 'json', value: String(normalized[column.name]) };
      }
    }
    return normalized;
  });
}

function validateObject(value, name) {
  if (!isPlainObject(value)) throw new SqlManagementError(400, `${name} must be an object.`);
  return value;
}

function columnMap(metadata) {
  return new Map(metadata.columns.map((column) => [column.name, column]));
}

function ensureKnownColumns(values, columns, name, { allowGenerated = false } = {}) {
  const result = [];
  for (const key of Object.keys(values)) {
    const column = columns.get(key);
    if (!column) throw new SqlManagementError(400, `${name} contains an unknown column: ${key}.`);
    if (!allowGenerated && column.generated) throw new SqlManagementError(400, `${key} is generated and cannot be changed.`);
    result.push(column);
  }
  return result;
}

function isJsonEnvelope(value) {
  return isPlainObject(value)
    && Object.keys(value).length === 2
    && value.mode === 'json'
    && typeof value.value === 'string';
}

function jsonText(value, column, name) {
  const text = isJsonEnvelope(value) ? value.value : JSON.stringify(value);
  if (typeof text !== 'string') throw new SqlManagementError(400, `${name}.${column.name} must be JSON.`);
  try {
    JSON.parse(text);
  } catch {
    throw new SqlManagementError(400, `${name}.${column.name} must contain valid JSON.`);
  }
  return text;
}

function jsonCast(column) {
  return column.type.toLowerCase() === 'jsonb' ? 'jsonb' : 'json';
}

function jsonValueExpression(value, column, name) {
  return `${sqlLiteral(jsonText(value, column, name))}::${jsonCast(column)}`;
}

function valueExpression(value, column, name) {
  if (value === undefined) throw new SqlManagementError(400, `${name}.${column.name} must not be undefined.`);
  if (isDefaultValue(value)) return 'DEFAULT';
  if (value === null) {
    if (!column.nullable) throw new SqlManagementError(400, `${name}.${column.name} cannot be null.`);
    return 'NULL';
  }
  if (isJsonColumn(column)) return jsonValueExpression(value, column, name);
  if (typeof value === 'object') {
    throw new SqlManagementError(400, `${name}.${column.name} must be a scalar.`);
  }
  if (typeof value === 'boolean' || typeof value === 'number' || typeof value === 'string') return sqlLiteral(value);
  throw new SqlManagementError(400, `${name}.${column.name} has an invalid value.`);
}

function equalityExpression(column, value, name) {
  if (isDefaultValue(value)) throw new SqlManagementError(400, `${name}.${column.name} cannot use DEFAULT.`);
  const identifier = sqlIdentifier(column.name);
  if (value === null) return `${identifier} IS NULL`;
  if (isJsonColumn(column)) {
    return `${identifier}::jsonb = ${sqlLiteral(jsonText(value, column, name))}::jsonb`;
  }
  return `${identifier} = ${valueExpression(value, column, name)}`;
}

function whereForKey(key, metadata, name) {
  const values = validateObject(key, name);
  const primaryKey = metadata.columns.filter((column) => column.primaryKey);
  if (primaryKey.length === 0) throw new SqlManagementError(400, 'Rows without a primary key are read-only.');
  const keyNames = Object.keys(values);
  if (keyNames.length !== primaryKey.length || primaryKey.some((column) => !Object.prototype.hasOwnProperty.call(values, column.name))) {
    throw new SqlManagementError(400, 'key must contain every primary-key column exactly once.');
  }
  ensureKnownColumns(values, columnMap(metadata), name, { allowGenerated: true });
  return primaryKey.map((column) => {
    if (values[column.name] === null) throw new SqlManagementError(400, `key.${column.name} cannot be null.`);
    return equalityExpression(column, values[column.name], name);
  });
}

function originalPredicates(original, metadata) {
  const values = validateObject(original, 'original');
  const columns = columnMap(metadata);
  const included = ensureKnownColumns(values, columns, 'original', { allowGenerated: true });
  if (included.length !== metadata.columns.length || metadata.columns.some((column) => !Object.prototype.hasOwnProperty.call(values, column.name))) {
    throw new SqlManagementError(400, 'original must contain every table column for optimistic concurrency.');
  }
  return metadata.columns.map((column) => equalityExpression(column, values[column.name], 'original'));
}

function createSqlManagement({ executePsql }) {
  if (typeof executePsql !== 'function') throw new TypeError('executePsql is required.');

  async function findMetadata(table) {
    const reference = parseTableReference(table);
    const matchSchema = reference.schema
      ? `AND c.table_schema = ${sqlLiteral(reference.schema)}`
      : '';
    const rows = await executePsql(`
SELECT c.table_schema AS schema, c.table_name AS table_name, c.column_name AS name,
       c.data_type AS type, c.is_nullable AS nullable, c.column_default AS "default",
       CASE WHEN c.is_generated = 'ALWAYS' OR c.is_identity = 'YES' THEN true ELSE false END AS generated,
       EXISTS (
         SELECT 1
         FROM information_schema.table_constraints tc
         JOIN information_schema.key_column_usage kcu
           ON tc.constraint_catalog = kcu.constraint_catalog
          AND tc.constraint_schema = kcu.constraint_schema
          AND tc.constraint_name = kcu.constraint_name
         WHERE tc.constraint_type = 'PRIMARY KEY'
           AND kcu.table_schema = c.table_schema
           AND kcu.table_name = c.table_name
           AND kcu.column_name = c.column_name
       ) AS primary_key,
       c.ordinal_position AS ordinal
  FROM information_schema.columns c
  JOIN information_schema.tables t
    ON t.table_catalog = c.table_catalog
   AND t.table_schema = c.table_schema
   AND t.table_name = c.table_name
 WHERE c.table_name = ${sqlLiteral(reference.name)}
       AND c.table_schema NOT IN ('pg_catalog', 'information_schema')
       AND t.table_type = 'BASE TABLE'
       ${matchSchema}
 ORDER BY c.table_schema, c.ordinal_position`, true);
    if (!Array.isArray(rows) || rows.length === 0) throw new SqlManagementError(404, 'Unknown table.');
    const schemas = new Set(rows.map((row) => String(row.schema)));
    if (schemas.size !== 1) throw new SqlManagementError(400, 'table name is ambiguous; use schema.table.');
    const schema = [...schemas][0];
    return { schema, name: reference.name, columns: normalizeColumns(rows) };
  }

  async function schema({ table }) {
    const metadata = await findMetadata(table);
    return {
      ok: true,
      table: canonicalTableName(metadata),
      columns: metadata.columns.map(publicColumn),
      primaryKey: metadata.columns.filter((column) => column.primaryKey).map((column) => column.name),
    };
  }

  async function query({ table, limit, offset, search }) {
    const metadata = await findMetadata(table);
    const rowLimit = normalizeLimit(limit);
    const rowOffset = normalizeOffset(offset);
    const searchText = normalizeSearch(search);
    const conditions = [];
    if (searchText) {
      const pattern = `%${searchText.replace(/[%_\\]/g, '\\$&')}%`;
      conditions.push(`(${metadata.columns.map((column) => `${sqlIdentifier(column.name)}::text ILIKE ${sqlLiteral(pattern)} ESCAPE '\\'`).join(' OR ')})`);
    }
    const primaryKey = metadata.columns.filter((column) => column.primaryKey);
    const orderBy = primaryKey.length > 0
      ? primaryKey.map((column) => sqlIdentifier(column.name)).join(', ')
      : 'ctid';
    const sql = `SELECT ${selectColumns(metadata.columns)} FROM ${qualifiedTable(metadata)}${conditions.length ? ` WHERE ${conditions.join(' AND ')}` : ''} ORDER BY ${orderBy} LIMIT ${rowLimit + 1} OFFSET ${rowOffset}`;
    const result = await executePsql(sql, true);
    const rows = normalizeReturnedRows(result, metadata);
    return {
      ok: true,
      table: canonicalTableName(metadata),
      rows: rows.slice(0, rowLimit),
      hasMore: rows.length > rowLimit,
    };
  }

  async function mutation({ table, action, values, key, original }) {
    if (!['insert', 'update', 'delete'].includes(action)) {
      throw new SqlManagementError(400, 'action must be "insert", "update", or "delete".');
    }
    const metadata = await findMetadata(table);
    if (metadata.columns.every((column) => !column.primaryKey)) {
      throw new SqlManagementError(400, 'Rows without a primary key are read-only.');
    }
    const tableName = qualifiedTable(metadata);
    let sql;
    if (action === 'insert') {
      const insertValues = validateObject(values, 'values');
      const columns = ensureKnownColumns(insertValues, columnMap(metadata), 'values');
      sql = columns.length === 0
        ? `INSERT INTO ${tableName} DEFAULT VALUES RETURNING *`
        : `INSERT INTO ${tableName} (${columns.map((column) => sqlIdentifier(column.name)).join(', ')}) VALUES (${columns.map((column) => valueExpression(insertValues[column.name], column, 'values')).join(', ')}) RETURNING *`;
    } else {
      const keyPredicates = whereForKey(key, metadata, 'key');
      const concurrencyPredicates = originalPredicates(original, metadata);
      const where = [...keyPredicates, ...concurrencyPredicates].join(' AND ');
      if (action === 'update') {
        const updateValues = validateObject(values, 'values');
        const columns = ensureKnownColumns(updateValues, columnMap(metadata), 'values');
        if (columns.length === 0) throw new SqlManagementError(400, 'values must not be empty.');
        sql = `UPDATE ${tableName} SET ${columns.map((column) => `${sqlIdentifier(column.name)} = ${valueExpression(updateValues[column.name], column, 'values')}`).join(', ')} WHERE ${where} RETURNING *`;
      } else {
        sql = `DELETE FROM ${tableName} WHERE ${where} RETURNING *`;
      }
    }
    const output = await executePsql(`WITH changed AS (${sql}) SELECT coalesce(json_agg(out), '[]'::json)::text FROM (SELECT ${selectColumns(metadata.columns, 'changed')} FROM changed) out`, false);
    let rows;
    try {
      rows = JSON.parse(String(output || '[]'));
    } catch {
      throw new SqlManagementError(500, 'Database returned an invalid mutation result.');
    }
    if (!Array.isArray(rows)) throw new SqlManagementError(500, 'Database returned an invalid mutation result.');
    rows = normalizeReturnedRows(rows, metadata);
    if (rows.length === 0) throw new SqlManagementError(409, 'Row was changed or no longer exists.');
    if (rows.length !== 1) throw new SqlManagementError(409, 'Mutation affected more than one row.');
    return { ok: true, changed: 1, row: rows[0] };
  }

  return { schema, query, mutation };
}

module.exports = {
  SqlManagementError,
  createSqlManagement,
  normalizeLimit,
  normalizeOffset,
  normalizeSearch,
  sqlIdentifier,
  sqlLiteral,
};
