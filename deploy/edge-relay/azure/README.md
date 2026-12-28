# Azure 前段リレー（H3-Azure 版）

設計: [docs/home-hosting-h3-azure-relay-plan_20261029.md](../../docs/home-hosting-h3-azure-relay-plan_20261029.md)
元計画: [docs/home-hosting-h1-h3-migration-plan_20261011.md](../../docs/home-hosting-h1-h3-migration-plan_20261011.md) §5 H3

構成: クライアント → Azure VM（UDP 9050 DNAT / TCP 443 HAProxy+PROXY v2）→ WireGuard（自宅から発信）→ Pi k3s。
自宅の IP・ポート開放・DDNS は不要になる。VM に秘密情報は置かない（TLS は自宅 traefik が終端）。

## ファイル

| ファイル | 用途 |
|---|---|
| `install-edge-relay.sh` | VM 内設定一括適用（WireGuard サーバー側 + nftables DNAT + HAProxy）。**VM 上で実行する** |
| `wireguard-home.conf.example` | Pi 側 wg-quick 設定例（値は自分で埋める。秘密鍵はリポジトリに置かない） |
| `home-forward.sh` | 自宅側終端（DNS ホスト 192.168.0.70）で wg0 → k3s（Pi）へ DNAT する nftables 設定 |
| `edge-relay-home-forward.service` | `home-forward.sh` を起動時に適用する systemd unit（`/usr/local/sbin/edge-relay-home-forward.sh` に置いて enable）。nft 設定は永続化されないため、これが無いと再起動で中継が止まる |
| `smoke-test.sh` | MAIN/外部ホストから到達確認（TCP 443、UDP 9050、内部専用ポートが閉じていること） |
| `edge-relay-nsg-updater.py` / `.service` / `.timer` | 自宅のグローバル IP が変わったら NSG の `allow-*-from-home` の送信元を自動で差し替える（DNS ホストで 5 分ごと）。下の「自宅 IP の自動追従」 |

VM 作成の az CLI は下記手順どおりユーザーが実行する（スクリプト化しない方針＝決定事項 4）。

## 準備手順（ユーザー作業）

### ステップ 0: 前提確認

- [ ] Azure for Students サブスクリプションが有効（クレジット残高をポータルで確認）
- [ ] ローカル PC に `az` CLI が入っている（無ければ https://aka.ms/azurecli）
- [ ] D7 実装済み（`AUTH_TRUSTED_PROXY_CIDRS`）。**未適用のまま 443 を通すと、Auth の IP 単位ロックアウトが全ユーザー共通になる**

### ステップ 1: az CLI の準備

```bash
az login
az account list --output table        # 学生サブスクリプションの ID を確認
az account set --subscription "<学生サブスクリプションID>"
```

### ステップ 2: リソースグループと VM の作成（Japan East / B1s / 動的 IP）

```bash
az group create --name seamless-edge-relay --location japaneast

# B1s は Azure for Students の無料枠（750時間/月・12ヶ月）対象。
# --public-ip-sku は既定（動的）＝決定事項 2。
az vm create \
  --resource-group seamless-edge-relay \
  --name edge-relay \
  --image Canonical:ubuntu-24_04-lts:server:latest \
  --size Standard_B1s \
  --admin-username azureuser \
  --generate-ssh-keys

# NSG: 公開集合は UDP 9050 / TCP 443 のみ。SSH は自宅の現グローバル IP に限定（決定事項 3）。
VM_NSG=$(az vm show -g seamless-edge-relay -n edge-relay --query networkProfile.networkInterfaces[0].id -o tsv | xargs az network nic show --ids | jq -r '.networkSecurityGroup.id')
az network nsg rule create -g seamless-edge-relay --nsg-name $(basename $VM_NSG) -n allow-game-udp \
  --priority 100 --direction Inbound --protocol Udp --destination-port-ranges 9050 --access Allow
az network nsg rule create -g seamless-edge-relay --nsg-name $(basename $VM_NSG) -n allow-auth-tls \
  --priority 110 --direction Inbound --protocol Tcp --destination-port-ranges 443 --access Allow
MY_IP=$(curl -s https://api.ipify.org)
az network nsg rule create -g seamless-edge-relay --nsg-name $(basename $VM_NSG) -n allow-wireguard-from-home \
  --priority 120 --direction Inbound --protocol Udp --destination-port-ranges 51820 --access Allow --source-address-prefixes $MY_IP
az network nsg rule create -g seamless-edge-relay --nsg-name $(basename $VM_NSG) -n allow-ssh-from-home \
  --priority 130 --direction Inbound --protocol Tcp --destination-port-ranges 22 --access Allow --source-address-prefixes $MY_IP

VM_IP=$(az vm show -g seamless-edge-relay -n edge-relay -d --query publicIps -o tsv)
echo "VM public IP: $VM_IP"
```

注意: 自宅 IP が動的な場合、`allow-wireguard-from-home` / `allow-ssh-from-home` の
`--source-address-prefixes` は IP が変わったら更新が必要（`az network nsg rule update` で差し替え）。
DNS ホストの `edge-relay-nsg-updater.timer` がこれを自動で行う（次節）。

#### 自宅 IP の自動追従（2026-11-30 導入、DNS ホスト 203.0.113.70）

- 5 分ごとに 3 つの取得元（ipify / checkip.amazonaws / ifconfig.me）を問い合わせ、2 つが一致した公開 IPv4 を採用する。
  NSG の `allow-wireguard-from-home` / `allow-ssh-from-home` と違えば Azure REST API で書き換える。
  WireGuard は自宅側から再接続し続けるので、NSG が直れば数秒でトンネルが戻る。
- 権限: サービスプリンシパル `edge-relay-nsg-updater`（appId `<APP_ID>`）。
  `Network Contributor` を **この NSG だけ** に付与。シークレットの期限は 2028-11 頃（2 年）で、切れる前に更新する。
- 既知の制限: GET と PUT の間に同一ルールが変更されると、競合検査なしに上書きする可能性がある。
- 秘密情報は DNS ホストの `/etc/edge-relay/nsg-updater.env`（root 600）だけに置く。リポジトリには入れない。
- 確認: `ssh dns 'journalctl -u edge-relay-nsg-updater -n 20 -o cat; systemctl list-timers edge-relay-nsg-updater.timer'`
- 書き換えずに差分だけ見る: `sudo systemd-run --wait --pipe -p EnvironmentFile=/etc/edge-relay/nsg-updater.env -p DynamicUser=yes -E DRY_RUN=1 /usr/bin/python3 /usr/local/sbin/edge-relay-nsg-updater.py`

再設置手順（Git Bash からは `MSYS_NO_PATHCONV=1` が必要。無いと `/subscriptions/...` が書き換えられて失敗する）:

```bash
export MSYS_NO_PATHCONV=1
set -euo pipefail
NSG_ID=$(az network nsg show -g seamless-edge-relay -n edge-relayNSG --query id -o tsv)
APP="<APP_ID>"
# この更新手順は既存のサービスプリンシパルと NSG の RBAC を前提とする。
# 事前に az ad app credential list --id "$APP" で古い資格情報の keyId を控える。
umask 077
tmp=$(mktemp)
trap 'rm -f "$tmp"' EXIT
az ad app credential reset --id "$APP" --append --years 2 -o json |
  NSG_ID="$NSG_ID" python -c 'import json,sys,os; d=json.load(sys.stdin); v=[d["tenant"],d["appId"],d["password"],os.environ["NSG_ID"]]; assert all(x and "\n" not in x and "\r" not in x for x in v); print("\n".join(k+"="+x for k,x in zip(("AZ_TENANT_ID","AZ_CLIENT_ID","AZ_CLIENT_SECRET","NSG_ID"),v)))' > "$tmp"
test "$(wc -l < "$tmp")" -eq 4
# 切替中は他の手動起動を行わず、timer を停止して既存の service が停止中と確認する。
ssh dns 'sudo systemctl stop edge-relay-nsg-updater.timer && test "$(sudo systemctl show -p ActiveState --value edge-relay-nsg-updater.service)" = inactive'
# 新 env を検証し、旧 env を root 600 で退避してから同一ディレクトリ内で原子的に置換する。
ssh dns 'sudo sh -c '"'"'set -eu; umask 077; t=$(mktemp /etc/edge-relay/.nsg-updater.XXXXXX); trap "rm -f $t" EXIT; cat > "$t"; test "$(wc -l < "$t")" -eq 4; test ! -e /etc/edge-relay/nsg-updater.env.rollback; install -o root -g root -m 600 /etc/edge-relay/nsg-updater.env /etc/edge-relay/nsg-updater.env.rollback; chmod 600 "$t"; mv -f "$t" /etc/edge-relay/nsg-updater.env'"'"'' < "$tmp"
# service が停止中と再確認し、今回の起動の終了コード・Result・起動直前以降のログを確認する。
ssh dns 'sudo sh -c '"'"'set -eu; u=edge-relay-nsg-updater.service; test "$(systemctl show -p ActiveState --value "$u")" = inactive; cursor=$(journalctl -u "$u" -n 0 --show-cursor | sed -n "s/^-- cursor: //p"); test -n "$cursor"; rc=0; systemctl start "$u" || rc=$?; result=$(systemctl show -p Result --value "$u"); journalctl -u "$u" --after-cursor="$cursor" -o cat; test "$rc" -eq 0 && test "$result" = success'"'"''
```

上記の起動が成功し、今回のログで認証・更新処理の成功を確認できた場合だけ、控えた古い資格情報を失効し、timer を再開する。別の手動起動が割り込んだ場合は成功と判断せず、切替をやり直す。

```bash
az ad app credential delete --id "$APP" --key-id "<OLD_KEY_ID>"
ssh dns 'sudo systemctl start edge-relay-nsg-updater.timer'
```

この失効コマンドを実行した時点から後は、結果にかかわらず旧 env へ戻さない（旧資格情報は失効済みの可能性があり、戻すと認証を失う）。失効の応答を受け取れなかった場合は `az ad app credential list --id "$APP"` で古い keyId が消えたかを照合し、残っていれば失効をやり直す。timer の再開に失敗した場合は、新 env のまま timer の再開だけをやり直す。

次の復旧手順は、失効コマンドを実行する前に限って使う。新 env での起動が失敗した場合や成功を確認できない場合は旧資格情報を失効せず、退避した env を戻す。原因を確認してから timer を再開する。

```bash
ssh dns 'sudo sh -c '"'"'set -eu; state=$(systemctl show -p ActiveState --value edge-relay-nsg-updater.service); case "$state" in inactive|failed) ;; *) exit 1 ;; esac; test -s /etc/edge-relay/nsg-updater.env.rollback; mv -f /etc/edge-relay/nsg-updater.env.rollback /etc/edge-relay/nsg-updater.env'"'"''
ssh dns 'sudo systemctl start edge-relay-nsg-updater.timer'
```

成功後の退避ファイルには旧シークレットが残るため、不要になったら root で安全に削除する。

再設置する場合は次を実行する。

```bash
scp edge-relay-nsg-updater.py edge-relay-nsg-updater.service edge-relay-nsg-updater.timer dns:/tmp/
ssh dns 'sudo install -m 755 /tmp/edge-relay-nsg-updater.py /usr/local/sbin/ && sudo install -m 644 /tmp/edge-relay-nsg-updater.{service,timer} /etc/systemd/system/ && sudo systemctl daemon-reload && sudo systemctl enable --now edge-relay-nsg-updater.timer'
```

### ステップ 3: 鍵の用意（Pi 側）

Pi 上で:

```bash
sudo mkdir -p /etc/wireguard
sudo sh -c 'umask 077; [ -f /etc/wireguard/privatekey ] || wg genkey > /etc/wireguard/privatekey; wg pubkey < /etc/wireguard/privatekey > /etc/wireguard/publickey'
sudo cat /etc/wireguard/publickey    # ← これを次のステップの WG_CLIENT_PUBLIC_KEY に渡す
```

### ステップ 4: VM 内設定の適用（SSH 接続して実行）

```bash
ssh azureuser@$VM_IP
sudo apt-get update && sudo apt-get install -y wireguard   # 先に wg コマンドだけ入れる
# リポジトリの deploy/edge-relay/azure/install-edge-relay.sh を scp する（ローカル側で）
# scp deploy/edge-relay/azure/install-edge-relay.sh azureuser@$VM_IP:
sudo env WG_CLIENT_PUBLIC_KEY='<ステップ3の公開鍵>' ./install-edge-relay.sh
# 出力された「VM 側 WireGuard 公開鍵」を記録する
```

### ステップ 5: Pi 側のトンネル設定

`deploy/edge-relay/azure/wireguard-home.conf.example` の値を埋めて
Pi の `/etc/wireguard/wg0.conf` に置き（600）、以下で常駐化:

```bash
sudo systemctl enable --now wg-quick@wg0
sudo wg show    # latest handshake が進むこと
```

VM 側でも `sudo wg show` で peer が handshake していることを確認する。

### ステップ 6: 経路の検証

```bash
# MAIN など外部視点から
./deploy/edge-relay/azure/smoke-test.sh $VM_IP
```

- TCP 443 はこの段階では自宅 traefik に `proxyProtocol.trustedIPs=10.99.0.1/32` が無いと
  PROXY protocol を受け取れず落ちる（A3 で traefik の設定と `AUTH_TRUSTED_PROXY_CIDRS` を適用）。
- UDP 9050 は Gateway が起動していれば到達する（LiteNetLib 握手はクライアントで確認）。

### この後（本リポジトリ側の作業）

1. traefik へ `proxyProtocol.trustedIPs=10.99.0.1/32` を設定、Pi の Auth に `AUTH_TRUSTED_PROXY_CIDRS` を設定（D7）。
2. A4 リハーサル（remote-load ボットで RTT/ロス/帯域/クレジット消費を実測）。
3. A5 切替: DNS（auth / gw.maiotanet.work、DNS only）を `$VM_IP` へ。**DNS 変更・公開はユーザー承認のうえ実施**。
   切り戻し用に stage7 の DDNS・ルーター転送は 1 週間残す。

### 切り戻し

- DNS を自宅側の値へ戻す（DDNS がまだ生きていれば自動）。
- VM を止める/削除する: `az vm deallocate -g seamless-edge-relay -n edge-relay`（停止中は課金ほぼ無し）/ `az group delete --name seamless-edge-relay`。
- Pi 側は `sudo systemctl disable --now wg-quick@wg0` でトンネルを落とすだけ。
