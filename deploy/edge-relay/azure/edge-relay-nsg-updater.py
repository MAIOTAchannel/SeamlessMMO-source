#!/usr/bin/env python3
"""自宅のグローバル IP が変わったら、Azure 前段リレーの NSG の送信元を書き換える。

dns ホスト（WireGuard の自宅側終端）で systemd timer から 5 分ごとに動かす。
標準ライブラリだけで動く（az CLI・jq は不要）。

設定は環境変数（/etc/edge-relay/nsg-updater.env を systemd が読み込む）:
  AZ_TENANT_ID, AZ_CLIENT_ID, AZ_CLIENT_SECRET  … NSG だけに権限を持つサービスプリンシパル
  NSG_ID   … /subscriptions/.../networkSecurityGroups/edge-relayNSG
  RULES    … カンマ区切り。既定 allow-wireguard-from-home,allow-ssh-from-home
  DRY_RUN  … 1 なら書き換えずに差分だけ出す
"""
import ipaddress
import json
import os
import signal
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

API_VERSION = "2023-09-01"
ARM = "https://management.azure.com"
IP_SOURCES = (
    "https://api.ipify.org",
    "https://checkip.amazonaws.com",
    "https://ifconfig.me/ip",
)
READ_ONLY_PROPS = ("provisioningState",)


def log(msg):
    print(msg, flush=True)


class DeadlineExceeded(Exception):
    pass


def http(method, url, headers=None, body=None, timeout=20):
    data = None
    if body is not None:
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
    req = urllib.request.Request(url, data=data, method=method, headers=headers or {})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        raw = resp.read()
        return json.loads(raw) if raw.strip().startswith((b"{", b"[")) else raw.decode().strip()


def validate_public_ip(value):
    ip = ipaddress.IPv4Address(value)
    if (not ip.is_global or ip.is_multicast or ip.is_reserved or ip.is_unspecified
            or ip.is_loopback or ip.is_link_local):
        raise ValueError("公開ユニキャスト IPv4 ではありません")
    return ip


def current_public_ip():
    """2 つ以上の取得元が一致した公開 IPv4 だけを採用する（1 つの取得元の誤答で NSG を壊さない）。"""
    seen = {}
    for url in IP_SOURCES:
        try:
            ip = validate_public_ip(http("GET", url, timeout=10))
        except (urllib.error.URLError, ValueError, OSError) as e:
            log(f"warn: {url} から取得できない: {e}")
            continue
        if not ip.is_global:
            log(f"warn: {url} が公開 IP でない値を返した: {ip}")
            continue
        seen[str(ip)] = seen.get(str(ip), 0) + 1
        if seen[str(ip)] >= 2:
            return str(ip)
    raise RuntimeError(f"グローバル IP を確定できない（取得結果: {seen}）")


def token(tenant, client_id, secret):
    body = urllib.parse.urlencode({
        "grant_type": "client_credentials",
        "client_id": client_id,
        "client_secret": secret,
        "scope": f"{ARM}/.default",
    }).encode()
    resp = http("POST", f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token",
                {"Content-Type": "application/x-www-form-urlencoded"}, body)
    return resp["access_token"]


def source_matches(props, ip):
    return props.get("sourceAddressPrefix") == ip and not props.get("sourceAddressPrefixes")


def main():
    env = os.environ
    nsg_id = env["NSG_ID"].rstrip("/")
    rules = [r.strip() for r in env.get("RULES", "allow-wireguard-from-home,allow-ssh-from-home").split(",") if r.strip()]
    dry_run = env.get("DRY_RUN") == "1"

    ip = current_public_ip()
    auth = {"Authorization": "Bearer " + token(env["AZ_TENANT_ID"], env["AZ_CLIENT_ID"], env["AZ_CLIENT_SECRET"]),
            "Content-Type": "application/json"}

    changed = 0
    for name in rules:
        url = f"{ARM}{nsg_id}/securityRules/{urllib.parse.quote(name)}?api-version={API_VERSION}"
        while True:
            rule = http("GET", url, auth)
            props = rule["properties"]
            state = props.get("provisioningState")
            if state != "Updating":
                break
            time.sleep(2)  # 全体の締め切りまで待ち、最新状態を再取得する。
        if state not in ("Succeeded", "Failed"):
            raise RuntimeError(f"{name}: 不明な provisioningState: {state!r}")
        old = props.get("sourceAddressPrefix") or ",".join(props.get("sourceAddressPrefixes") or [])
        if state == "Succeeded" and source_matches(props, ip):
            continue
        log(f"{name}: 送信元 {old} -> {ip}" + ("（DRY_RUN）" if dry_run else ""))
        if dry_run:
            continue
        for k in READ_ONLY_PROPS:
            props.pop(k, None)
        props["sourceAddressPrefix"] = ip
        props["sourceAddressPrefixes"] = []
        http("PUT", url, auth, {"properties": props})
        for _ in range(30):
            observed = http("GET", url, auth)["properties"]
            state = observed.get("provisioningState")
            if state == "Succeeded" and source_matches(observed, ip):
                break
            if state == "Failed":
                raise RuntimeError(f"{name}: 更新が Failed になった")
            time.sleep(2)
        else:
            raise RuntimeError(f"{name}: 30 回の状態確認で送信元 {ip} の反映を確認できない")
        changed += 1

    log(f"ok: ip={ip} 更新 {changed} 件" if changed else f"ok: ip={ip} 変更なし")


def run():
    try:
        main()
    except urllib.error.HTTPError as e:
        log(f"error: HTTP {e.code} {e.url}: {e.read()[:500]!r}")
        return 1
    except Exception as e:  # noqa: BLE001 — timer の失敗を journal に残すため
        if isinstance(e, DeadlineExceeded):
            raise
        log(f"error: {e}")
        return 1
    return 0


def deadline_handler(signum, frame):
    raise DeadlineExceeded("全体の制限時間を超過")


if __name__ == "__main__":
    signal.signal(signal.SIGALRM, deadline_handler)
    signal.alarm(160)
    try:
        result = run()
    except DeadlineExceeded as e:
        log(f"error: {e}")
        result = 1
    sys.exit(result)
