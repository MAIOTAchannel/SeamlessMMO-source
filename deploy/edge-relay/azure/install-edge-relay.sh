#!/usr/bin/env bash
# Azure VM（前段リレー）の VM 内設定を一括適用する。
# 使い方（VM 上、root 権限で）:
#   sudo env WG_CLIENT_PUBLIC_KEY=<Piの公開鍵> [その他の変数] ./install-edge-relay.sh
#
# このスクリプトは秘密情報をリポジトリへ書き戻さない。WireGuard の秘密鍵は
# /etc/wireguard/privatekey（600）にだけ置く。
#
# 環境変数（既定値）:
#   WG_PORT              WireGuard 待ち受け UDP ポート（51820）
#   WG_TUNNEL_ADDR       VM 側トンネルアドレス（10.99.0.1/30）
#   WG_CLIENT_ADDR       Pi 側トンネルアドレス（10.99.0.2/30）
#   WG_CLIENT_PUBLIC_KEY Pi 側の公開鍵（必須）
#   GAME_UDP_PORT        クライアント用 UDP（9050）
#   AUTH_TCP_PORT        Auth TLS 中継 TCP（443）
#   UDP_FLOW_LIMIT       1 送信元あたりの新規 UDP フロー上限/秒（50。0 で無効）
set -euo pipefail

WG_PORT="${WG_PORT:-51820}"
WG_TUNNEL_ADDR="${WG_TUNNEL_ADDR:-10.99.0.1/30}"
WG_CLIENT_ADDR="${WG_CLIENT_ADDR:-10.99.0.2/30}"
WG_CLIENT_PUBLIC_KEY="${WG_CLIENT_PUBLIC_KEY:?WG_CLIENT_PUBLIC_KEY に Pi 側の公開鍵を指定してください}"
GAME_UDP_PORT="${GAME_UDP_PORT:-9050}"
AUTH_TCP_PORT="${AUTH_TCP_PORT:-443}"
UDP_FLOW_LIMIT="${UDP_FLOW_LIMIT:-50}"

WG_SERVER_ADDR="${WG_TUNNEL_ADDR%%/*}"
WG_CLIENT_IP="${WG_CLIENT_ADDR%%/*}"

[[ $GAME_UDP_PORT =~ ^[0-9]+$ && $GAME_UDP_PORT -ge 1 && $GAME_UDP_PORT -le 65535 ]] || { echo "GAME_UDP_PORT 不正" >&2; exit 2; }
[[ $AUTH_TCP_PORT =~ ^[0-9]+$ && $AUTH_TCP_PORT -ge 1 && $AUTH_TCP_PORT -le 65535 ]] || { echo "AUTH_TCP_PORT 不正" >&2; exit 2; }

echo "== パッケージ導入 =="
apt-get update -qq
apt-get install -y -qq wireguard nftables haproxy jq

echo "== カーネル転送の有効化 =="
install -D -m 644 /dev/null /etc/sysctl.d/60-edge-relay.conf
printf 'net.ipv4.ip_forward=1\nnet.ipv4.conf.all.rp_filter=0\n' > /etc/sysctl.d/60-edge-relay.conf
sysctl --system >/dev/null

echo "== WireGuard（サーバー側） =="
if [[ ! -f /etc/wireguard/privatekey ]]; then
    umask 077
    wg genkey > /etc/wireguard/privatekey
fi
umask 077
wg pubkey < /etc/wireguard/privatekey > /etc/wireguard/publickey
SERVER_PUBLIC_KEY=$(cat /etc/wireguard/publickey)

install -m 600 /dev/null /etc/wireguard/wg0.conf
cat > /etc/wireguard/wg0.conf <<EOF
[Interface]
Address = ${WG_TUNNEL_ADDR}
ListenPort = ${WG_PORT}
PrivateKey = $(cat /etc/wireguard/privatekey)

[Peer]
# 自宅側（Pi k3s）。トンネルは自宅から張り、Keepalive で維持する。
PublicKey = ${WG_CLIENT_PUBLIC_KEY}
AllowedIPs = ${WG_CLIENT_ADDR}
EOF

systemctl enable --now wg-quick@wg0

echo "== nftables（UDP DNAT + 送信元フロー上限） =="
if [[ $UDP_FLOW_LIMIT -gt 0 ]]; then
    METER_RULE="meter game_udp_flood { ip saddr timeout 30s limit rate over ${UDP_FLOW_LIMIT}/second burst 100 packets } drop"
else
    METER_RULE=""
fi
install -m 600 /dev/null /etc/nftables.d-edge-relay.nft
cat > /etc/nftables.d-edge-relay.nft <<EOF
#!/usr/sbin/nft -f
# 前段リレー: 公開集合は UDP ${GAME_UDP_PORT} と TCP ${AUTH_TCP_PORT} のみ。
# それ以外は NSG も含めて全部閉じる。内部専用ポートはこの VM に存在しない。

table ip edge_relay {
    chain prerouting {
        type nat hook prerouting priority dstnat; policy accept;
        udp dport ${GAME_UDP_PORT} dnat to ${WG_CLIENT_IP}:${GAME_UDP_PORT}
    }

    chain postrouting {
        type nat hook postrouting priority srcnat; policy accept;
        oifname "wg0" masquerade
    }

    chain input {
        type filter hook input priority filter; policy accept;
        # UDP ゲームポートへの新規フロー数を送信元ごとに絞る（フラッド抑制。A4 で実測して調整）
        udp dport ${GAME_UDP_PORT} ct state new ${METER_RULE}
    }
}
EOF
mkdir -p /etc/nftables.d
ln -sf /etc/nftables.d-edge-relay.nft /etc/nftables.d/edge-relay.nft
# Debian/Ubuntu の nftables.service は /etc/nftables.conf のみを読むため include を入れる
grep -q 'include "/etc/nftables.d/\*\.nft"' /etc/nftables.conf 2>/dev/null || \
    printf '\ninclude "/etc/nftables.d/*.nft"\n' >> /etc/nftables.conf
nft -f /etc/nftables.d-edge-relay.nft
systemctl enable --now nftables.service

echo "== HAProxy（TCP 443 → wg0:443、PROXY protocol v2） =="
install -m 644 /dev/null /etc/haproxy/haproxy.cfg
cat > /etc/haproxy/haproxy.cfg <<EOF
global
    log /dev/log local0
    maxconn 4096
    user haproxy
    group haproxy
    daemon

defaults
    log global
    mode tcp
    timeout connect 5s
    timeout client  60s
    timeout server  60s

# Auth TLS。終端は自宅の traefik が行い、VM は暗号化のまま転送する。
# send-proxy-v2 で元のクライアント IP を traefik へ渡す（traefik 側は
# proxyProtocol.trustedIPs=${WG_SERVER_ADDR}/32 を設定すること）。
frontend auth_tls
    bind *:${AUTH_TCP_PORT}
    default_backend auth_home

backend auth_home
    server home ${WG_CLIENT_IP}:${AUTH_TCP_PORT} send-proxy-v2
EOF

systemctl restart haproxy
systemctl enable --now haproxy

echo
echo "== 適用完了 =="
echo "VM 側 WireGuard 公開鍵（Pi の wg0.conf [Peer] PublicKey へ）:"
echo "  ${SERVER_PUBLIC_KEY}"
echo
echo "確認コマンド:"
echo "  wg show                     # 自宅側からの handshake を待つ"
echo "  nft list ruleset            # DNAT と meter を確認"
echo "  systemctl status haproxy"
echo "  ss -ulpn | grep ${GAME_UDP_PORT} ; ss -tlnp | grep ${AUTH_TCP_PORT}"
