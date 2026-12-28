# Grafana の埋め込み (`deploy/k8s-grafana-embed`)

`docs/control-panel-remote-only-redesign_20261116.md` §4.10（R7）の設定です。
制御パネルの「検索とグラフ」ページに、Grafana のダッシュボードを iframe で表示します。
既存の `deploy/pi/import-and-deploy.sh` には組み込んでいません。

## ファイル一覧

| ファイル | 内容 |
|---|---|
| `grafana-values.example.yaml` | `kube-prometheus-stack` の Grafana の values（埋め込みの許可、`frame-ancestors`、Access の JWT 認証、Viewer 固定） |
| `tunnel-routes.example.yaml` | Cloudflare Tunnel に足す Grafana 用の公開ホスト名 |
| `networkpolicy-grafana.example.yaml` | Grafana の Pod 向け NetworkPolicy の案（今は適用しない。下の「入れていない設定」） |

## 現状（2026-11-17 に読取りで確認）

- helm のリリースは `kube-prom`（`monitoring`、`kube-prometheus-stack-87.19.0`、リビジョン 1）。Grafana は 13.1.1。
- `grafana.ini` は既定のまま。Service `kube-prom-grafana` は 80 番で、NodePort 30030 で LAN に出ている。
- `monitoring` に NetworkPolicy はない。

## 適用の順番

1. **Cloudflare（アカウントの操作）**
   - パネルと同じ Tunnel に、公開ホスト名 `grafana.maiotanet.work` を足す。接続先は `http://kube-prom-grafana.monitoring.svc.cluster.local:80`。
   - Access に `grafana.maiotanet.work` 用のアプリケーションを作り、パネルと同じポリシー（許可するメールアドレス 1 件）を付ける。AUD タグを控える。パネル用とは別の値になる。
2. **Grafana**
   - `grafana-values.example.yaml` の `<your-team>` と `<your-grafana-access-aud>` を置き換え、冒頭のコマンドで適用する。Grafana の Pod が入れ替わる。
3. **パネル**
   - `seamless-panel` の ConfigMap `panel-config` に `CP_GRAFANA_URL` を足し、パネルを再起動する。
   - パネルは Grafana のダッシュボード一覧を開く。以前の `CP_GRAFANA_DASHBOARDS` は使わない（残っていても無視される）。

## 適用後に確かめること

- Access を通らない要求を Grafana が拒否する。Cloudflare 経由では、ログイン画面を経ずに Viewer として入る。
- Cloudflare Access の `aud`（配列）が `expect_claims` と一致する。一致しなければ、Grafana のログに JWT の検証失敗が出る。
- パネル以外のページからは埋め込めない（`frame-ancestors`）。
- Viewer で Explore と編集ができない。
- LAN（`http://192.168.0.71:30030`）から、今までどおり管理者でログインできる。

## 入れていない設定

| 設定 | 入れていない理由 |
|---|---|
| `root_url` / `domain` | ログイン後の転送先が公開ホスト名に固定され、LAN からの管理者ログインが公開ホスト名へ飛ばされる。Grafana は、サブパスで公開しないかぎり、要求のホスト名で動く |
| `cookie_secure: true` | LAN の経路は http なので、Cookie が保存されず、管理者でログインできなくなる |
| `cookie_samesite: none` | パネルと Grafana は同じ `maiotanet.work` の下にあり、同一サイトとして扱われる。既定の `lax` で iframe にも Cookie が送られる |
| `disable_login_form: true` | LAN からの管理者ログインができなくなる。Cloudflare 経由では JWT で自動的に入るので、ログイン画面は出ない |
| NetworkPolicy | NodePort 経由の LAN からの接続を許可する書き方を、実機で確かめていない。入れ方を誤ると LAN から開けなくなる |

LAN の経路を閉じてよいなら、この 5 つを入れて設計書どおりの強さにできます。
