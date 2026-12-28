'use strict';

/**
 * Emit a single-line JSON operation log to stdout.
 * Only fixed non-sensitive metadata fields are serialized; SQL text,
 * written values, passwords, tokens, and keys are never included.
 */
function formatOperationLogEntry({ actor, timestamp, action, target, result, statusCode, reason }) {
  const entry = {
    type: 'control-panel.operation',
    ts: timestamp || new Date().toISOString(),
    actor: typeof actor === 'string' && actor ? actor : 'unknown',
    action: String(action || ''),
    target: String(target || ''),
    result: String(result || ''),
  };
  if (Number.isInteger(statusCode)) {
    entry.statusCode = statusCode;
  }
  if (typeof reason === 'string' && reason) {
    entry.reason = reason;
  }
  return `${JSON.stringify(entry)}\n`;
}

function createOperationLogger(writeLine = (line) => process.stdout.write(line)) {
  return function emitOperationLog(fields) {
    const line = formatOperationLogEntry(fields || {});
    writeLine(line);
    return line;
  };
}

module.exports = {
  createOperationLogger,
  formatOperationLogEntry,
};
