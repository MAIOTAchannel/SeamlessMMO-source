#!/usr/bin/env bash
# 自宅側フォワーダ（WireGuard 終端ホスト、例: DNS ホスト 10.99.0.2）で実行する。
# Azure VM から wg0 経由で届いた公開集合トラフィックを、k3s ノード（traefik/Gateway）へ DNAT する。
#
#   TCP 443  → <K3S_IP>:443（traefik、HAProxy の PROXY v2 ヘッダーはそのまま透過）
#   UDP 9050 → <K3S_IP>:9050（Gateway）
#
# 戻り経路のため LAN 側で masquerade する（traefik/Gateway からはこのホストの LAN IP が送信元に見える。
# したがって traefik の proxyProtocol.trustedIPs にこのホストの LAN IP を追加すること
# → edge-relay-a3-apply ワークフローの traefik_trusted_ips 入力）。
#
# 使い方（対象ホスト上、root）:
#   sudo env K3S_IP=192.168.0.71 ./home-forward.sh [--remove]
set -euo pipefail

K3S_IP="${K3S_IP:?K3S_IP=<k3sノードのLAN IP> を指定してください}"
GAME_UDP_PORT="${GAME_UDP_PORT:-9050}"
AUTH_TCP_PORT="${AUTH_TCP_PORT:-443}"
LAN_IF="${LAN_IF:-$(ip -4 route show default | awk '{print $5; exit}')}"
LAN_IP="${LAN_IP:-$(ip -4 addr show "$LAN_IF" | awk '/inet /{print $2; exit}' | cut -d/ -f1)}"

[[ $K3S_IP =~ ^[0-9.]+$ ]] || { echo "K3S_IP 不正" >&2; exit 2; }

echo "LAN_IF=$LAN_IF LAN_IP=$LAN_IP K3S_IP=$K3S_IP"

if [[ "${1:-}" == "--remove" ]]; then
    nft delete table ip edge_relay_home 2>/dev/null || true
    echo "edge_relay_home テーブルを削除しました（切り戻し完了）"
    exit 0
fi

sysctl -qw net.ipv4.ip_forward=1
grep -q '^net.ipv4.ip_forward=1' /etc/sysctl.conf /etc/sysctl.d/*.conf 2>/dev/null || \
    printf 'net.ipv4.ip_forward=1\n' > /etc/sysctl.d/60-edge-relay-home.conf

nft -f /dev/stdin <<EOF
table ip edge_relay_home {
    chain prerouting {
        type nat hook prerouting priority dstnat - 10; policy accept;
        iifname "wg0" ip daddr 10.99.0.2 tcp dport ${AUTH_TCP_PORT} dnat to ${K3S_IP}:${AUTH_TCP_PORT}
        iifname "wg0" ip daddr 10.99.0.2 udp dport ${GAME_UDP_PORT} dnat to ${K3S_IP}:${GAME_UDP_PORT}
    }

    chain postrouting {
        type nat hook postrouting priority srcnat - 10; policy accept;
        oifname "${LAN_IF}" ip saddr 10.99.0.0/30 masquerade
    }
}
EOF

echo
echo "== 適用完了 =="
echo "traefik の trustedIPs に ${LAN_IP}/32 を追加すること（edge-relay-a3-apply の traefik_trusted_ips 入力）。"
echo "確認: nft list table ip edge_relay_home"
echo "切り戻し: sudo $0 --remove"
