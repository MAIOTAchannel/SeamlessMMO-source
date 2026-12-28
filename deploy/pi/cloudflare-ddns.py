#!/usr/bin/env python3
"""Cloudflare の A レコードを自宅回線の現在のグローバル IPv4 へ追従させる DDNS 更新。

第7段階の一般公開用（docs/startertown-zone-stage7-home-server-exposure_20261025.md）。
Pi で systemd timer から定期実行する想定（deploy/pi/cloudflare-ddns.service / .timer）。
標準ライブラリだけで動く。

安全側の方針（誤った値を公開 DNS へ書くより、更新しないほうを選ぶ）:
  - 現在 IP は独立した2系統（Cloudflare の trace と ipify）で取得し、一致したときだけ採用する。
  - プライベート/CGNAT/予約アドレスは拒否する。CF_EXPECTED_PREFIX があれば、その範囲外も拒否する。
  - レコードは常に proxied=false（DNS only）。ゲームの UDP は Cloudflare プロキシを通らない。
  - 対象名は zone 配下に限る。API の検索結果も同名 type=A か検査し、外れたら何も書かない。
  - 同名 A レコードが複数ある場合は曖昧なので更新しない。更新は PATCH で値だけ変える。

設定（環境変数。systemd では EnvironmentFile=/etc/seamless/cloudflare-ddns.env）:
  CF_API_TOKEN        必須。権限 Zone.DNS=Edit と Zone.Zone=Read。秘密情報。
  CF_ZONE_NAME        既定 maiotanet.work
  CF_ZONE_ID          任意（32桁16進）。指定時も zone 名が CF_ZONE_NAME と一致するか確認する
  CF_RECORDS          既定 auth.maiotanet.work,gw.maiotanet.work（カンマ区切り）
  CF_TTL              既定 60（秒。1 は Cloudflare の自動）
  CF_EXPECTED_PREFIX  任意（強く推奨）。許可する IPv4 CIDR（カンマ区切り）。
                      日本の IPoE（v6プラス/MAP-E、DS-Lite、transix 等）では、2系統が一致しグローバルに
                      見える「地域共有の IPv4」が返り、スクリプトでは見分けられない。回線の割当範囲で縛る。

使い方:
  cloudflare-ddns.py              # 必要なときだけ更新
  cloudflare-ddns.py --dry-run    # 何を変えるかだけ表示（DNS は変更しない）
  cloudflare-ddns.py --self-test  # ネットワークを使わない判定の検査だけ実行
終了コード: 0 = 変更なし/更新成功、1 = 設定/取得/API の失敗、2 = 安全のため更新を見送った
"""
from __future__ import annotations

import argparse
import http.client
import ipaddress
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

API = "https://api.cloudflare.com/client/v4"
TIMEOUT_SECONDS = 10
USER_AGENT = "seamless-cloudflare-ddns/1"


class SkipUpdate(Exception):
    """安全のため更新を見送る（誤更新より未更新を選ぶ）。"""


def log(message: str) -> None:
    print(message, flush=True)


def public_ipv4(text: str) -> ipaddress.IPv4Address:
    """文字列をグローバル IPv4 として解釈する。プライベート/CGNAT/予約は拒否する。"""
    address = ipaddress.ip_address(text.strip())
    if address.version != 4:
        raise ValueError(f"IPv4 ではありません: {address}")
    if address in ipaddress.ip_network("100.64.0.0/10"):
        raise ValueError(f"CGNAT アドレスです（外部から届きません）: {address}")
    if not address.is_global:
        raise ValueError(f"グローバルアドレスではありません: {address}")
    return address


def parse_cloudflare_trace(body: str) -> str:
    for line in body.splitlines():
        key, _, value = line.partition("=")
        if key == "ip":
            return value
    raise ValueError("trace 応答に ip= がありません")


def http_get_text(url: str) -> str:
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(request, timeout=TIMEOUT_SECONDS) as response:
        return response.read(4096).decode("ascii", errors="replace")


def detect_ip() -> ipaddress.IPv4Address:
    """2系統で取得し、両方取れて一致したときだけ返す。"""
    results = {}
    sources = {
        "cloudflare-trace": lambda: parse_cloudflare_trace(http_get_text("https://1.1.1.1/cdn-cgi/trace")),
        "ipify": lambda: http_get_text("https://api.ipify.org"),
    }
    for name, fetch in sources.items():
        try:
            results[name] = public_ipv4(fetch())
        except (OSError, ValueError, urllib.error.URLError, http.client.HTTPException) as error:
            raise SkipUpdate(f"現在 IP を {name} から取得できません: {error}") from error
    values = set(results.values())
    if len(values) != 1:
        raise SkipUpdate(f"取得元で IP が食い違います: {results}")
    return values.pop()


def check_expected_prefix(ip: ipaddress.IPv4Address, prefixes: list) -> None:
    if prefixes and not any(ip in prefix for prefix in prefixes):
        raise SkipUpdate(f"検出 IP {ip} が CF_EXPECTED_PREFIX の範囲外です（共有 IPv4/回線変更の可能性）")


class CloudflareClient:
    def __init__(self, token: str):
        self._token = token

    def call(self, method: str, path: str, payload: dict | None = None) -> dict:
        data = json.dumps(payload).encode() if payload is not None else None
        request = urllib.request.Request(
            API + path,
            data=data,
            method=method,
            headers={
                "Authorization": f"Bearer {self._token}",
                "Content-Type": "application/json",
                "User-Agent": USER_AGENT,
            },
        )
        try:
            with urllib.request.urlopen(request, timeout=TIMEOUT_SECONDS) as response:
                body = json.load(response)
        except urllib.error.HTTPError as error:
            # トークンは表示しない。Cloudflare のエラー本文だけを出す。
            detail = error.read(2048).decode("utf-8", errors="replace")
            raise RuntimeError(f"Cloudflare API {method} {path} が HTTP {error.code}: {detail}") from error
        if not body.get("success"):
            raise RuntimeError(f"Cloudflare API {method} {path} が失敗: {body.get('errors')}")
        return body

    def zone_name_of(self, zone_id: str) -> str:
        return str(self.call("GET", f"/zones/{zone_id}")["result"]["name"]).lower().rstrip(".")

    def zone_id(self, zone_name: str) -> str:
        zones = self.call("GET", f"/zones?name={urllib.parse.quote(zone_name)}")["result"]
        if len(zones) != 1:
            raise RuntimeError(f"zone {zone_name} が一意に見つかりません（{len(zones)} 件）")
        return zones[0]["id"]

    def a_records(self, zone_id: str, name: str) -> list:
        return self.call("GET", f"/zones/{zone_id}/dns_records?type=A&name={urllib.parse.quote(name)}")["result"]


def plan_record(name: str, existing: list, ip: str, ttl: int) -> tuple:
    """1 レコード分の操作を決める。戻り値は (動作, 対象レコード)。"""
    for record in existing:
        # API の絞り込みを信用しきらず、同名 type=A 以外が返ったら何も書かない。
        if record.get("type") != "A" or str(record.get("name", "")).lower().rstrip(".") != name:
            raise SkipUpdate(f"{name} の検索結果に想定外のレコードがあります: {record.get('type')} {record.get('name')}")
    if len(existing) > 1:
        raise SkipUpdate(f"{name} の A レコードが {len(existing)} 件あり曖昧なので更新しません")
    if not existing:
        return "create", None
    record = existing[0]
    if record.get("content") == ip and record.get("proxied") is False and int(record.get("ttl", 0)) == ttl:
        return "keep", record
    return "update", record


def load_settings() -> dict:
    token = os.environ.get("CF_API_TOKEN", "").strip()
    if not token:
        raise RuntimeError("CF_API_TOKEN が未設定です（/etc/seamless/cloudflare-ddns.env）")
    zone_name = os.environ.get("CF_ZONE_NAME", "maiotanet.work").strip().rstrip(".").lower()
    records = [r.strip().rstrip(".").lower() for r in os.environ.get(
        "CF_RECORDS", "auth.maiotanet.work,gw.maiotanet.work").split(",") if r.strip()]
    for record in records:
        if record != zone_name and not record.endswith("." + zone_name):
            raise RuntimeError(f"{record} は zone {zone_name} 配下ではありません")
    ttl = int(os.environ.get("CF_TTL", "60"))
    if ttl != 1 and not 60 <= ttl <= 86400:
        raise RuntimeError("CF_TTL は 1（自動）または 60〜86400 にしてください")
    zone_id = os.environ.get("CF_ZONE_ID", "").strip()
    if zone_id and not re.fullmatch(r"[0-9a-f]{32}", zone_id):
        raise RuntimeError("CF_ZONE_ID は 32 桁の16進数にしてください（値の後ろにコメントを書かない）")
    prefixes = []
    for text in os.environ.get("CF_EXPECTED_PREFIX", "").split(","):
        if text.strip():
            network = ipaddress.ip_network(text.strip(), strict=False)
            if network.version != 4:
                raise RuntimeError(f"CF_EXPECTED_PREFIX は IPv4 CIDR にしてください: {text}")
            prefixes.append(network)
    return {
        "token": token,
        "zone_name": zone_name,
        "zone_id": zone_id,
        "records": records,
        "ttl": ttl,
        "expected_prefixes": prefixes,
    }


def run(dry_run: bool) -> int:
    settings = load_settings()
    detected = detect_ip()
    check_expected_prefix(detected, settings["expected_prefixes"])
    if not settings["expected_prefixes"]:
        log("warn: CF_EXPECTED_PREFIX 未設定（IPoE の共有 IPv4 を見分けられません）")
    ip = str(detected)
    client = CloudflareClient(settings["token"])
    if settings["zone_id"]:
        zone_id = settings["zone_id"]
        actual = client.zone_name_of(zone_id)
        if actual != settings["zone_name"]:
            raise RuntimeError(f"CF_ZONE_ID の zone は {actual} で、CF_ZONE_NAME {settings['zone_name']} と一致しません")
    else:
        zone_id = client.zone_id(settings["zone_name"])

    # 先に全レコードの計画を立て、1件でも曖昧なら何も書かない。
    plans = []
    for name in settings["records"]:
        action, record = plan_record(name, client.a_records(zone_id, name), ip, settings["ttl"])
        plans.append((name, action, record))

    changed = 0
    for name, action, record in plans:
        if action == "keep":
            log(f"keep   {name} = {ip}")
            continue
        before = record.get("content") if record else "(なし)"
        log(f"{action:<6} {name}: {before} -> {ip}{'  [dry-run]' if dry_run else ''}")
        if dry_run:
            continue
        if action == "create":
            client.call("POST", f"/zones/{zone_id}/dns_records",
                        {"type": "A", "name": name, "content": ip, "ttl": settings["ttl"], "proxied": False})
        else:
            # PATCH で値だけ変える（PUT は comment/tags 等まで置き換えてしまう）。
            client.call("PATCH", f"/zones/{zone_id}/dns_records/{record['id']}",
                        {"content": ip, "ttl": settings["ttl"], "proxied": False})
        changed += 1
    log(f"done: changed={changed} ip={ip}")
    return 0


def self_test() -> int:
    """ネットワークを使わない判定ロジックの検査。"""
    assert str(public_ipv4("203.0.113.136")) == "203.0.113.136"
    for bad in ("192.168.0.71", "10.0.0.1", "100.64.0.1", "100.127.255.254", "127.0.0.1", "::1", "not-an-ip"):
        try:
            public_ipv4(bad)
        except ValueError:
            continue
        raise AssertionError(f"拒否すべき値を受け入れた: {bad}")
    assert parse_cloudflare_trace("fl=1\nip=203.0.113.136\nts=1") == "203.0.113.136"

    rec = {"id": "r1", "type": "A", "name": "gw.maiotanet.work", "content": "203.0.113.136", "proxied": False, "ttl": 60}
    assert plan_record("gw.maiotanet.work", [], "203.0.113.136", 60) == ("create", None)
    assert plan_record("gw.maiotanet.work", [rec], "203.0.113.136", 60)[0] == "keep"
    assert plan_record("gw.maiotanet.work", [dict(rec, name="GW.maiotanet.work.")], "203.0.113.136", 60)[0] == "keep"
    assert plan_record("gw.maiotanet.work", [rec], "203.0.113.137", 60)[0] == "update"
    assert plan_record("gw.maiotanet.work", [dict(rec, proxied=True)], "203.0.113.136", 60)[0] == "update"
    for bad_existing in ([rec, rec],
                         [dict(rec, type="AAAA")],
                         [dict(rec, name="auth.maiotanet.work")]):
        try:
            plan_record("gw.maiotanet.work", bad_existing, "203.0.113.136", 60)
        except SkipUpdate:
            continue
        raise AssertionError(f"曖昧/想定外のレコードを更新対象にした: {bad_existing}")

    check_expected_prefix(ipaddress.ip_address("203.0.113.136"), [ipaddress.ip_network("203.0.113.136/32")])
    check_expected_prefix(ipaddress.ip_address("203.0.113.136"), [])
    try:
        check_expected_prefix(ipaddress.ip_address("203.0.113.136"), [ipaddress.ip_network("203.0.113.0/24")])
    except SkipUpdate:
        pass
    else:
        raise AssertionError("許可範囲外の IP を通した")
    log("self-test: ok")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--dry-run", action="store_true", help="DNS を変更せず計画だけ表示する")
    parser.add_argument("--self-test", action="store_true", help="ネットワークを使わない検査だけ実行する")
    args = parser.parse_args()
    if args.self_test:
        return self_test()
    try:
        return run(args.dry_run)
    except SkipUpdate as reason:
        log(f"skip: {reason}")
        return 2
    except (RuntimeError, OSError, ValueError, urllib.error.URLError) as error:
        log(f"error: {error}")
        return 1
    except Exception as error:  # 想定外もトレースバックは出さず、型とメッセージだけ残す
        log(f"error: {type(error).__name__}: {error}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
