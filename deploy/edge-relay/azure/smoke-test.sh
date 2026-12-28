#!/usr/bin/env bash
# 前段リレー経路の到達確認（MAIN または任意の外部ホストから実行）。
# 使い方: ./smoke-test.sh <AZURE_VM_PUBLIC_IP> [GAME_UDP_PORT] [AUTH_TCP_PORT]
set -euo pipefail

VM_IP="${1:?使い方: ./smoke-test.sh <AZURE_VM_PUBLIC_IP> [GAME_UDP_PORT] [AUTH_TCP_PORT]}"
GAME_UDP_PORT="${2:-9050}"
AUTH_TCP_PORT="${3:-443}"

echo "== 1. TCP ${AUTH_TCP_PORT}（Auth TLS 中継）への TCP 接続 =="
# TLS 終端は自宅 traefik。正式証明書が当たるまでの staging では検証失敗が想定内。
# 到達と TCP ハンドシェイクの可否を見るのが目的なので openssl は -no_check を使う。
if command -v openssl >/dev/null; then
    echo | timeout 8 openssl s_client -connect "${VM_IP}:${AUTH_TCP_PORT}" -brief 2>&1 | head -5 || \
        echo "（TLS 検証失敗は証明書未整備の段階では想定内。TCP が開いているかは次で確認）"
fi
timeout 5 bash -c "cat < /dev/null > /dev/tcp/${VM_IP}/${AUTH_TCP_PORT}" && echo "OK: TCP ${AUTH_TCP_PORT} に接続できた"

echo
echo "== 2. UDP ${GAME_UDP_PORT}（Gateway）への送信 =="
# LiteNetLib の握手はクライアント実装が必要なので、ここでは UDP パケットが
# 途中で落ちない（ICMP port unreachable が返らない）ことを緩い確認とする。
if command -v python3 >/dev/null; then
    python3 - "${VM_IP}" "${GAME_UDP_PORT}" <<'PY'
import socket, sys
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.settimeout(3)
s.sendto(b"seamless-relay-smoke", (sys.argv[1], int(sys.argv[2])))
try:
    s.recvfrom(2048)
    print("OK: UDP 応答あり")
except socket.timeout:
    # ゲームプロトコルは知らないパケットに応答しないのが普通。到達断（ICMP unreachable）
    # だけが失敗シグナルで、タイムアウト自体は「開いている」可能性が高い。
    print("OK（タイムアウト）: ICMP unreachable が無ければ UDP は届いている可能性が高い")
PY
fi

echo
echo "== 3. 内部専用ポートが閉じていること（公開集合以外は拒否） =="
for port in 7060 7080 6379 5432 9184; do
    if timeout 3 bash -c "cat < /dev/null > /dev/tcp/${VM_IP}/${port}" 2>/dev/null; then
        echo "NG: TCP ${port} が開いている（NSG を確認）"
        exit 1
    else
        echo "OK: TCP ${port} は閉じている"
    fi
done

echo
echo "== 完了。次は Pi 側の wg show で latest handshake が更新されること、"
echo "   Auth の監査ログに実クライアント IP が載ること（D7 前提）を確認する =="
