'use strict';

const crypto = require('crypto');

// Pi（Ubuntu for Raspberry Pi）は SSH でログインするたびに update-motd の一式
// （landscape-sysinfo、pemmican など）を実行するため、状態取得のたびに新しい SSH を
// 張ると Pi の CPU を圧迫し、Redis の応答が遅れて ZoneManager がタイムアウトした。
// 複数の kubectl を 1 回の SSH で順に実行し、区切り行で出力を分ける。

// commands: buildKubectlRemoteCommand が返す、引用済みのリモートコマンド文字列の配列。
function buildBatchRemoteScript(commands, token = crypto.randomBytes(6).toString('hex')) {
  const marker = `__CP_BATCH_${token}__`;
  const parts = commands.map((command, index) =>
    `${command} 2>/dev/null; rc=$?; printf '\\n${marker} ${index} %s\\n' "$rc"`);
  return { script: parts.join('; '), marker };
}

// 区切り行ごとに stdout を分け、コマンドの順に { code, stdout } を返す。
// 区切りが出なかったコマンド（SSH 切断など）は code: -1 とする。
function parseBatchOutput(output, marker, count) {
  const results = Array.from({ length: count }, () => ({ code: -1, stdout: '' }));
  const pattern = new RegExp(`\\n?${marker} (\\d+) (\\d+)\\n?`, 'g');
  let cursor = 0;
  let match;
  const text = String(output || '');
  while ((match = pattern.exec(text)) !== null) {
    const index = Number(match[1]);
    if (index >= 0 && index < count) {
      results[index] = { code: Number(match[2]), stdout: text.slice(cursor, match.index) };
    }
    cursor = pattern.lastIndex;
  }
  return results;
}

module.exports = { buildBatchRemoteScript, parseBatchOutput };
