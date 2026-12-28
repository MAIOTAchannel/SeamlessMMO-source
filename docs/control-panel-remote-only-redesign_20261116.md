# 制御パネル再設計：実環境（k3s と i3 の ZoneServer）専用パネル

2026-11-16 / 状態：設計 第4版（ユーザー承認済み 2026-11-16。第3版でログ回りを `docs/audit-normal-postgres-loki-plan_20261116.md` に合わせ、第4版で Grafana の埋め込み（§4.10）を足した。2026-11-16 実装に合わせて §4.2 と §4.3 を訂正。同日、残っていた判断を確定し、Full の対象者の編集（§4.11、R8）を足した。これもユーザー承認済み。2026-11-17 に R1〜R6 を完了し、パネルは Pi の Pod として稼働中。実施状況は §6.1。R7 は設定案のみ、R8 は未着手） / 対象：`tools/control-panel`

以下、`docs/audit-normal-postgres-loki-plan_20261116.md` を「ログ計画」と呼ぶ。

## 1. 決まっていること

ユーザーの回答（2026-11-16）で次が決まった。

| 項目 | 決定 |
|---|---|
| 扱う対象 | Pi の k3s と、i3server の ZoneServer の2つ |
| 撤去 | このPCでのバックエンド起動、Docker Compose 配置、legacy プロファイル、通信表示・劣化プロキシ、Unity ビルド・起動（Client / Editor 起動を含む）、LAN 待受（`CP_BIND_HOST`） |
| 残す補助機能 | データ管理、ログの追尾。当初の回答は「データ管理、ログ・監査」だったが、ログ計画で AuditLog の撤去が確定したため、取得量の変更画面とプレイヤーログ検索は持たない（§4.9） |
| パネルを動かす場所 | Pi。k3s の Pod として動かす（§4.2） |
| i3 の ZoneServer の起動方法 | systemd のユニットに変える（§4.3） |
| 外からのアクセス | Cloudflare 経由。書込み操作も、本人確認を通れば許可する |
| 本番データの書込み | 破壊的な操作に、対象名の入力による確認を付ける |
| 監査 collector | 配備しない（ログ計画 D6 で AuditLog は撤去）。パネルは collector につなぐ機能を持たない |
| イベントとログの検索 | Grafana で行う（PostgreSQL の `gamelog` と Loki）。検索の機能はパネルに作らず、Grafana の画面をパネルに埋め込む（§4.10） |
| 公開ホスト名 | パネルは `mmopanel.maiotanet.work`、Grafana は `grafana.maiotanet.work` |
| 入れる人 | ユーザー本人のメールアドレス1件だけ。値は設計書とリポジトリには書かない |
| Full の対象者の一覧 | パネルから編集できるようにする（§4.11） |
| パネルの操作記録 | Normal のイベントとして PostgreSQL にも入れる（§4.9） |
| ローカルで一式を立てる手段 | この再設計には含めない |
| 今回の成果物 | この設計書まで |

「Cloudflare 経由」は、ブラウザーでパネルを開く経路と解釈している。

## 2. 現状（2026-11-16 に読取りだけで確認）

### 2.1 パネル

`server.js` 6,128 行、`public/index.html` 3,205 行。複雑さの大半は「6つのバックエンド × Local / Docker / k3s / 使わない」の混在対応から来ている。今は開発機から SSH 越しに kubectl を実行して k3s を操作している。

### 2.2 Pi（192.168.0.71、arm64）

| 項目 | 状態 |
|---|---|
| k3s `default` | auth、gateway、zonemanager、progress、redis（各 1/1）、progress-postgres（1/1） |
| 監査 collector | 未配備（`deploy/k8s-audit` は「未適用」の雛形）。ログ計画 P5 で雛形ごと削除される |
| 監視 | kube-prometheus-stack（Prometheus と Grafana）が入っている。Loki とログの収集ツールは入っていない（ログ計画 §2.3 の記述による。今回は確認していない） |
| NetworkPolicy | 6本。ZoneManager、Redis、PostgreSQL、Progress は決まった相手からしか受け付けない。Pi のホストから ZoneManager の ClusterIP へも届かなかった |
| Node.js、cloudflared | どちらも入っていない |
| SSH 秘密鍵 | ない（Pi から i3 へは今は入れない） |
| ディスク | SD 29GB、使用 82%、空き 5.2GB |
| 負荷 | load average 3.7、ログイン中セッション 21 |

### 2.3 i3server（192.168.0.50、x86_64）

| 項目 | 状態 |
|---|---|
| 起動方法 | `~/seamless/start-zones.sh` が `nohup` で4つを起動する。systemd のユニットはない |
| ZoneManager への接続 | i3 から Pi へ SSH の転送を張り、`127.0.0.1:17061` を使う（鍵 `id_ed25519_pi`、11-09 から稼働） |
| 設定と秘密値 | `zone-env.sh`、`zone-secrets.env`（600） |
| ログ | `~/seamless/logs/ZoneServer-<ゾーン名>.log` |
| メトリクス | 各プロセスが `0.0.0.0:11000〜11003` で待受 |
| Node.js | v22.23.0 |

**今動いているのは3つだけだった。** StarterTown（21、ポート 10000）と StarterTownSouth（24、10003）は 11-10 の起動のまま。StarterTownWest（22、10001）は今日 06:33 に `~/.seamless-west-stage-…` という別の場所から起動されている。StarterTownEast（23、10002）のプロセスは見当たらない。原因は調べていない。

`start-zones.sh` の `pkill` は `zonebuilds/` を探しているが、実際のパスは `zone-builds/` で、古いプロセスを止められない。

## 3. 範囲

### 3.1 パネルが行うこと

| 機能 | 内容 |
|---|---|
| k3s の状態 | ワークロードの希望数と Ready 数、Pod の再起動回数と負荷 |
| k3s の操作 | scale、rollout restart |
| ゾーンの状態 | ZoneManager の `/api/zones`（登録、在籍人数、drain 状態）と、i3 のプロセス状態を突き合わせて表示する |
| ゾーンの操作 | drain / undrain（ZoneManager）、ゾーン単位の起動・停止・再起動（i3） |
| ログ | k3s の Pod ログ、i3 の ZoneServer ログの追尾（今流れている行を見る用途）。過去のログとイベントの検索は Grafana（§4.9） |
| データ管理 | PostgreSQL（`progress` データベース）、Redis、Auth アカウント |
| Grafana の埋め込み | ログとイベントの検索、負荷のグラフを、パネルの中に表示する（§4.10） |
| Full の対象者の編集 | 全 tick を記録する対象プレイヤーと期限の一覧を編集する（§4.11） |
| Cloudflare 経由のアクセス | §4.6 |

### 3.2 撤去するもの

| 機能 | 主な対象 |
|---|---|
| legacy プロファイル | `currentProfile`、`/api/profile`、`CP_PROFILE`、`CP_GATEWAY_PROJECT` |
| このPCでのバックエンド起動 | `ManagedProc`、`launchByKey`、`startCluster`、`launchBatch`、`launchSmartDebug`、`buildLocal*Env`、`ClusterSecrets`、スキーマ適用、ビルド系 API |
| ローカル Redis / PostgreSQL の管理 | `game-redis-store.js`、`game-postgres-store.js`、`game-postgres-secret.ps1` |
| Docker Compose 配置 | `pollDockerState`、`startAllDocker`、`compose-start-plan.js`、`compose-zone-lifecycle.js` |
| 実行場所の混在 | `placement.js`、`placement-state.js`、接続ルール、依存先変更の検知、秘密値の一本化 |
| Unity ビルド・起動 | `unity-build-*.js`、`unity-worker-client.js`、`editor-close-window.*`、起動引数エディタ、`world-launch-guard.js`、`startertown-zone-profile.js` |
| 通信表示・劣化プロキシ | `traffic-monitor.js`、`traffic-sources.js`、`LossyUdpProxy` |
| 監査（AuditLog）まわり | ログ取得設定とプレイヤーログの2ページ、`logging-management.js`、`player-log-reader.js`、`local-audit-launcher.js`、`audit-producer-*.js`、`audit-runtime-control.js`、`main-recovery-*`、`control-panel-main.cmd`、`CP_AUDIT_*` の設定 |
| k3s の Secret 読取と SSH 越しのトンネル | `getK3sExtendedSecrets`、`getK3sZoneServerEnv`、各 `ensureK3s*Tunnel` |
| LAN 待受 | `CP_BIND_HOST`、プライベート IP の許可 |
| 開発中機能のソース配置表示 | `feature-availability.js` |

## 4. 設計

### 4.1 全体の構成

```
ブラウザー ─HTTPS─> Cloudflare（Access で本人確認）
                       │ Tunnel（Pi から外向き）
   ┌───────────────────▼──────────────── Pi の k3s ─┐
   │ cloudflared ──> パネル（Pod）                    │
   │                  ├─ kubectl ─> API サーバー       │  状態、scale、restart、logs、exec
   │                  ├─ HTTP ───> zonemanager         │  ゾーン一覧、drain
   │                  └─ SSH ────────────────────────┼──> i3server の zonectl
   └────────────────────────────────────────────────┘      （状態、起動・停止、ログ）
```

### 4.2 パネルを Pod として動かす

Pi のホストに直接入れるのではなく、k3s の Pod にする。

| 観点 | Pod（採用） | ホストの systemd |
|---|---|---|
| 操作できる範囲 | ServiceAccount の RBAC で k3s が強制する | `maiota` の kubeconfig を使うことになり、クラスター全体を操作できる |
| 入れるもの | イメージに Node.js と kubectl を含める | Pi に Node.js を入れる |
| 更新 | 既存の CI/CD でイメージを配る | 手作業で置き換える |
| SSH の負荷 | SSH を使わない。09-26 の「SSH ログインのたびに motd が走る」問題が起きない | 同じく使わない |

RBAC は `default` ネームスペースの Role に絞る。

| 許可 | 用途 |
|---|---|
| pods・deployments・statefulsets・events の get / list / watch | 状態表示 |
| pods/log の get | ログ追尾 |
| deployments/scale の patch、deployments の patch | scale、rollout restart |
| pods/exec の create | データ管理（psql、redis-cli、Auth の管理 CLI） |
| metrics の読取 | Pod の負荷 |
| configmaps の get / patch（Full の対象者の一覧を持つ ConfigMap 1つだけを、名前で指定する） | Full の対象者の編集（§4.11） |

Secret の読取、apply、delete にあたる権限は付けない。`deployments` の patch は rollout restart のために付けるが、権限としてはイメージなど Deployment の定義の変更もできる。また `pods/exec` は、権限としては `default` の全 Pod に対して任意のコマンドを実行できる。どちらも RBAC では絞れないため、「`deployments` への patch は rollout restart 用の固定の内容だけを送る」「`pods/exec` は固定のコマンドしか実行しない」の2つは、パネルのコードで守る。今は README の約束で守っている制約が、k3s の権限とコードの両方で効くようになる。

**ネットワーク。** パネルは専用のネームスペース（例 `seamless-panel`）に置く。既存の NetworkPolicy に次の2点を足す。

- `zonemanager-internal-only` に、パネルの Pod からの 7060 番を許可する。
- パネルの Pod は、cloudflared の Pod からの接続だけ受け付ける。

Redis と PostgreSQL へは `kubectl exec` で入るため、NetworkPolicy の変更は要らない。

**イメージ。** `node:22` 系に kubectl と openssh-client を足した arm64 イメージを、既存のワークフローと同じ方式で ghcr に置く。Pi の空きは 5.2GB で、10-21 にはイメージの GC と同時 pull で SD の I/O が詰まった。イメージは小さく保ち、初回の pull は他の配備と重ねない。

### 4.3 i3 の ZoneServer

**起動方法を systemd に変える。** 今の `nohup` では、状態の確認が `ps` の文字列一致になり、落ちても戻らず、止める対象も取り違えうる（§2.3 の `pkill`）。ゾーン1つを1ユニットにする。

```
seamless-zone@StarterTown.service
seamless-zone@StarterTownWest.service
seamless-zone@StarterTownEast.service
seamless-zone@StarterTownSouth.service
seamless-zm-tunnel.service        ZoneManager への SSH 転送（今の 17061）
zone-launch                       固定パスの起動スクリプト（各ユニットの ExecStart）
```

ビルドのフォルダー名とゾーン名は一致しない（StarterTown は StarterTownCore）。

ゾーンごとの値（ビルドのフォルダー、ポート、ゾーン ID）は `~/seamless/zones/<名前>.env` に置く。`zone-env.sh` は `export` 付きで systemd の `EnvironmentFile` では読めず、秘密値のうち2つは起動時に名前を付け替えている（`ACTIVE_SECRET` と `RECOVERY_SECRET` を `ZONE_OUTBOX_LEASE_*_CREDENTIAL` に渡す）ため、固定パスの起動スクリプト `zone-launch` が `zone-env.sh`・`zone-secrets.env`・`zones/<名前>.env` を読み込んで ZoneServer を `exec` で起動する。秘密値の置き場所と権限は変えない。ユニットの登録には sudo が要るため、i3 での導入はユーザーの作業になる。

**標準出力の行き先。** ログ計画では、ZoneServer は戦闘などのイベントを1行 JSON で標準出力に書き、i3 の収集ツールがそれを読んで PostgreSQL と Loki に送る。`zonectl.conf` の `ZONECTL_LOG_MODE` 1か所で、ZoneServer の出力先（`-logFile -` による journald 出力と `~/seamless/logs/ZoneServer-<名前>.log` 出力）と `zonectl logs` の追尾先が同時に切り替わる。ログ計画 P3 で収集ツールを入れるときにどちらかに確定する。

**パネルからの操作は `zonectl` だけに絞る。** Pi には i3 へ入る鍵がないので、パネル専用の鍵を新しく作る。i3 の `authorized_keys` では、その鍵に `command="/home/maiota/seamless/zonectl"` と `restrict` を付け、シェルも転送も使えないようにする。

| `zonectl` の命令 | 動作 |
|---|---|
| `status` | 全ゾーンのユニット状態、PID、起動時刻、実行ファイルのパスを JSON で返す |
| `start <名前>` / `stop <名前>` / `restart <名前>` | 該当ユニットへの `systemctl` |
| `logs <名前>` | ログの追尾。SSH が切れたら終了する |

`<名前>` は `zones/` にある名前と完全一致するものだけ受け付ける。バイナリの差し替え、設定の変更、秘密値の読取は `zonectl` に入れない。鍵が漏れても、できるのは4つのゾーンの起動・停止とログの閲覧までになる。Full の対象者の編集（§4.11）を入れた後は、これに一覧の読み書き（2命令）が加わる。

鍵は k3s の Secret としてパネルの Pod にマウントする。i3 のホスト鍵は固定して検証する（初回接続で黙って受け入れない）。

**停止の前に drain を促す。** 在籍者のいるゾーンを止めようとしたら、人数を表示し、drain を先に行うよう案内する。それでも止める場合は §4.5 の確認を通す。

**表示は2つの情報を突き合わせる。** ZoneManager に登録があるのにユニットが動いていない、ユニットは動いているのに登録がない、想定と違うパスから起動されている、を区別して表示する。ただし `zonectl status` は systemd の外で起動されたプロセスを見つけられないため、systemd へ切り替えた後は、手動で起動されたプロセスは「ZoneManager に登録があるのにユニットが動いていない」として現れる。§2.3 の East と West は、今の構成ならこの表示で気づける状態である。

### 4.4 モジュールと画面

`server.js` を削って縮めるのではなく、小さな入口を新しく書く。今の `server.js` はローカル起動の状態が API の各所に入り込んでいる。

```
tools/control-panel/
  server.js          入口。HTTP、SSE、ルーティング
  access.js          Cloudflare Access の JWT 検証
  k3s.js             kubectl の実行、状態の周期取得、ログ追尾
  workloads.js       scale / rollout restart の検証と実行
  zones.js           ZoneManager の読取と drain、i3 の zonectl 呼出し、突き合わせ
  data-exec.js       psql / redis-cli / Auth CLI の実行
  full-targets.js    Full の対象者の一覧の検証、ConfigMap と i3 への書込み、突き合わせ（R8）
  （流用）http-security.js、k3s-batch.js、sql-management.js、redis-management.js、
          auth-management.js
  public/index.html
deploy/k8s-panel/    Deployment、Service、ServiceAccount、Role、NetworkPolicy、cloudflared
deploy/i3/           ユニットのひな形、zonectl、導入手順
```

`k3s.js` は kubectl を直接呼ぶ。開発機で画面を試すときのために、kubectl を SSH 越しに呼ぶ切替を1つだけ残す（開発専用で、Pod では使わない）。

| ページ | 内容 |
|---|---|
| 全体ステータス | k3s のワークロード、ゾーンの一覧と在籍人数、食い違いの警告、最終取得時刻 |
| サーバー運用 | ワークロードの scale と restart、ゾーンの drain と起動・停止・再起動 |
| ログコンソール | Pod または ZoneServer を選んで追尾 |
| データ管理 | 今の3タブ |
| 検索とグラフ | Grafana の埋め込み（§4.10） |
| Full の対象者 | 一覧の表示と編集（§4.11） |

ページは今の7つから6つになる。

### 4.5 データ管理と破壊的な操作の確認

接続先の解決（`resolveDataTarget` など）はなくなり、常に k3s を対象にする。

| 対象 | 実行方法 |
|---|---|
| PostgreSQL | `kubectl exec -i progress-postgres-0 -- psql -U progress -d progress` |
| Redis | `kubectl exec -i deploy/redis -- redis-cli` |
| Auth アカウント | `kubectl exec -i deploy/auth -- dotnet /app/AuthServer.dll --control-panel-users` |

次の操作は、対象名を入力して一致したときだけ実行する。確認はサーバー側でも検証する（画面だけの確認にしない）。

- 行の削除、アカウントの削除
- Redis の DEL と任意コマンド
- SELECT 以外の SQL の直接実行
- scale を 0 にする、rollout restart
- 在籍者のいるゾーンの停止・再起動

### 4.6 Cloudflare 経由のアクセス

cloudflared を k3s の Deployment として動かし、名前付き Tunnel でパネルの Service へつなぐ。Tunnel のトークンは k3s の Secret に置く。ルーターのポート開放は要らない。

**入口はこの1つだけにする。** LAN 待受をなくしたので、自宅からも Cloudflare を通って開く。そのため、パネルは**すべての要求**に Access の JWT を求める（Pod の死活確認用の1パスを除く）。経路を見分ける必要がなく、判定が単純になる。

| 検証 | 内容 |
|---|---|
| Access の署名 | `Cf-Access-Jwt-Assertion` の JWT を、チームドメインの公開鍵で検証する。署名、`aud`、`iss`、有効期限を見る。Node 標準の `crypto` で実装する |
| 利用者 | JWT のメールアドレスが、許可リスト（環境変数）にあること。Access のポリシーと二重に確かめる |
| Host / Origin | `Host` が公開ホスト名と完全一致、`Origin` が `https://<公開ホスト名>` |
| 設定の不足 | チームドメイン、`aud`、公開ホスト名、許可リストのどれかが欠けていたら起動しない |

Access の設定だけに頼ると、ポリシーを付け忘れた時点で、本番データを操作できるパネルが無認証で公開される。パネル側の検証はそれを防ぐためにある。公開鍵が取得できない間は 503 で拒否し、検証なしでは通さない。

操作の記録として、誰が（JWT のメールアドレス）、いつ、何をしたかを、標準出力に1行 JSON で残す。値や秘密は書かない。保存と検索は §4.9 のとおり収集ツールと Grafana に任せる。

SSE は、無通信で切られないよう 15〜30 秒ごとに空のコメント行を送る。

Tunnel の作成、DNS レコード、Access のアプリケーションとポリシーの作成は、Cloudflare のアカウント操作であり、ユーザーが行う。

### 4.7 守ること

1. k3s への操作は RBAC の範囲（§4.2）に限る。Secret は読まない。RBAC では絞れない `pods/exec` の固定コマンドと `deployments` の patch の固定内容は、§4.2 のとおりパネルのコードで守る。
2. scale の上限（マニフェスト規定値の2倍、ZoneManager は 1 固定）は今のまま保つ。
3. i3 への操作は `zonectl` の5命令に限る。Full の対象者の編集（§4.11）を入れた後は、一覧の読み書きを足した7命令に限る。
4. 状態の取得は重ねて起動しない。前の回が終わっていなければ次を始めない（09-26 の暴走の再発防止）。
5. 取得に失敗した値を 0 や「正常」と表示しない。未取得・失敗・古い値を区別する。
6. 秘密値（Tunnel のトークン、i3 の鍵）はブラウザーへ送らず、ログにも出さない。
7. パネルは `gamelog` データベースと Loki に書き込まない。書き込むのは収集ツールだけ（ログ計画 D1）。

### 4.8 障害時の動作

| 事象 | 動作 |
|---|---|
| Pi または k3s が止まった | パネルも止まり、外から開けない。この間は開発機から SSH と kubectl で直接対応する。パネルは復旧の手段にならない |
| i3 に SSH が通らない | ゾーンのプロセス状態を「未取得」と表示し、起動・停止は 503 で拒否する。ZoneManager 由来の一覧と drain は使える |
| ZoneManager が応答しない | ゾーン一覧を「未取得」と表示する。i3 のプロセス状態は表示する |
| kubectl が時間切れ | その回を失敗として表示し、次の周期まで再試行しない |
| 操作の途中でパネルが再起動した | k3s と systemd が受理した操作はそのまま進む。パネルは状態を読み直すだけで、再実行しない |
| Cloudflare の障害 | 外からも自宅からも開けない。上と同じく直接対応する |

### 4.9 ログの扱い（ログ計画との分担）

ログ計画は、自作の AuditLog（collector、journal、専用スキーマ）をやめ、各サーバーが標準出力に書いた行を収集ツール（第一候補 Fluent Bit）で運ぶ構成に変える。Normal のイベントは Pi の PostgreSQL の `gamelog` データベースと i3 の Loki に、それ以外の行は Loki に入り、どちらも Grafana で調べる。パネルはこの経路の外に置く。

| 用途 | 担当 | パネルの関わり |
|---|---|---|
| 今流れているログを見る | パネルのログコンソール（`kubectl logs -f`、`zonectl logs`） | 残す。収集ツールや Loki が止まっていても使える |
| 過去のログを探す | Grafana の Loki データソース | 検索は作らない。Grafana の画面を埋め込む（§4.10） |
| プレイヤーの履歴（入場、アイテム取得、戦闘、認証操作）を調べる | Grafana の PostgreSQL データソース（`gamelog`、読み取り専用ロール） | 検索は作らない。今の「プレイヤーログ」ページは撤去し、Grafana のダッシュボードを埋め込む |
| 取得量の切替（Off / Normal、Full の対象者） | サーバー単位は環境変数、Full の対象者は一覧の設定ファイル（k3s は ConfigMap、i3 はファイル。ログ計画 D4） | 今の「ログ取得設定」ページは撤去。Full の対象者の一覧だけ、パネルから編集する（§4.11） |
| パネル自身の操作記録 | 標準出力へ1行 JSON。Normal のイベントとして、収集ツールが PostgreSQL と Loki へ運ぶ | 書くだけ |

決めたこと：

- **AuditLog のモジュールは新しいパネルへ移さない。** ログ計画 P4 の「取得量の変更画面を外す」と P5 の「制御パネルの監査まわりを削除する」は、R2 で旧 `server.js` を消すときに同時に満たされる。ログ計画が先に進んだ場合は、その時点で消えているだけで、R2 の内容は変わらない。
- **データ管理は `gamelog` を扱わない。** PostgreSQL タブの接続先は `progress` データベースに固定する。`gamelog` は Grafana の読み取り専用ロールで見る。パネルの `kubectl exec` は PostgreSQL の Pod の中で動くので、技術的には `gamelog` にも届く。これは §4.2 の `pods/exec` と同じく、パネルのコードで守る制約になる。
- **ログの検索のために RBAC は増やさない。** 検索は Grafana に任せる。増えるのは、Full の対象者の編集のための ConfigMap 1つへの get / patch だけである（§4.11）。
- **操作記録は Normal のイベントとして PostgreSQL にも入れる（2026-11-16 確定）。** パネルの操作（scale、restart、drain、ゾーンの起動・停止、データの書込み、Full の対象者の変更）を、ログ計画 P1 で決めるイベントの一覧に足す。パネルは、P1 で決まる目印と形式に合わせて標準出力へ書く。項目は、操作した人（JWT のメールアドレス）、時刻、操作の種類、対象、結果までとし、SQL の本文や書き込んだ値、秘密は入れない。
- **形式が決まる前に R2 を実装する場合。** 操作記録を1か所の関数から出すようにしておき、P1 で形式が決まったらその関数だけを直す。収集ツールが入るまでは Pod のログとして残るだけで、Pod が作り直されると消える。
- **収集ツールが読む範囲にパネルを含める。** パネルは `seamless-panel` ネームスペースで動くので、ログ計画 P3 で k3s に入れる収集ツールは、`default` に加えてこのネームスペースの Pod のログも読む必要がある。
- **メールアドレスが `gamelog` に入る。** 入れる人は本人1件だけだが、個人情報がデータベースと Loki に残る。保持期間はほかのイベントと同じ扱いになる。

ログ計画によって、i3 には Loki と収集ツールが、Pi には収集ツールが増える。パネルはそれらを起動・停止する対象に含めない（`zonectl` はゾーンのユニットだけを扱う）。k3s 側の収集ツールが `default` に Deployment または DaemonSet として入った場合、状態表示には他のワークロードと同じく出る。

### 4.10 Grafana の埋め込み

パネルに「検索とグラフ」のページを足し、Grafana のダッシュボードを iframe で表示する。検索やグラフの機能はパネルに作らない。

**Grafana は別のホスト名で出す。** 同じ Tunnel に公開ホスト名をもう1つ足し（例 `grafana.maiotanet.work`）、cloudflared から Grafana の Service へ直接つなぐ。パネルは Grafana への通信を中継しない。

```
ブラウザー ─> mmopanel.maiotanet.work   ─> cloudflared ─> パネル
     └ iframe ─> grafana.maiotanet.work ─> cloudflared ─> Grafana ─> Prometheus / gamelog / Loki
```

| 観点 | 別のホスト名（採用） | パネルが `/grafana/` で中継する |
|---|---|---|
| パネルの API との分離 | オリジンが別なので、Grafana の画面で動くスクリプトはパネルの API を呼べない（パネルは `Origin` の完全一致を求める。§4.6） | 同じオリジンになる。Grafana 側の不具合や、HTML を含むダッシュボードから、scale や削除の API を呼べてしまう |
| パネルのコード | iframe を置くだけ | HTTP と WebSocket の中継を書く必要がある |
| Cookie | 2つのホスト名は同じ `maiotanet.work` の下なので、ブラウザーは同一サイトとして扱い、iframe の中でも Access の Cookie が送られる | 問題にならない |

**本人確認。** Grafana 用にも Access のアプリケーションを作り、パネルと同じポリシーを付ける。Grafana 自身にも Access の JWT を検証させる（Grafana の JWT 認証で、ヘッダー `Cf-Access-Jwt-Assertion`、チームドメインの公開鍵、`aud` の一致、メールアドレスを利用者名にする）。パネルと同じく、Access のポリシーを付け忘れても無認証では開かない。Grafana のログイン画面と、ユーザー名・パスワードでのログインは、この経路では使わない。

**Grafana 側の設定（kube-prometheus-stack の values）。**

| 設定 | 内容 |
|---|---|
| 埋め込みの許可 | `allow_embedding` を有効にする。あわせて、埋め込める親をパネルのホスト名だけに限る（`frame-ancestors`） |
| JWT 認証 | 上記。自動で作る利用者の権限は Viewer |
| 公開 URL | `root_url` を Grafana の公開ホスト名にする |
| NetworkPolicy | Grafana の Pod は、cloudflared と、今つながっている相手からだけ受け付ける |

**権限は Viewer にする。** Viewer は、用意されたダッシュボードを見ることと、その変数（プレイヤーID、操作ID、時間帯）を変えることができる。データソースへ自由な SQL や LogQL を投げる Explore は使えない。`gamelog` のデータソースは読み取り専用ロールなので、Viewer でも Editor でも書き込みはできない。Explore を使いたい場合の扱いは §8 の 6。

**表示するもの。**

| 表示 | 中身 | 使えるようになる時期 |
|---|---|---|
| 負荷のグラフ | 既存の Prometheus のダッシュボード | Grafana の設定を入れた時点 |
| プレイヤーの履歴 | ログ計画 P3 で作るダッシュボード（`gamelog` の SQL と、同じ時間帯の Loki のログ） | ログ計画 P3 の後 |
| ログの検索 | Loki のダッシュボード | 同上 |

パネルは、表示するダッシュボードの一覧（名前と URL）を設定として持つ。データ管理の Auth アカウントの行から、そのプレイヤーID を変数に入れた履歴のダッシュボードへ移れるようにする。埋め込みは Grafana の枠を省いた表示（kiosk）にし、「Grafana で開く」リンクも置く。

**うまく表示できないとき。** iframe の中で Access のログインが要る状態になると、ログイン画面は iframe の中に出せない可能性がある。そのときは、理由と「Grafana を別タブで開く」リンクを表示する。別タブで一度ログインすれば、iframe にも表示される想定だが、実機で確かめていない（§9）。Grafana が止まっていても、パネルのほかのページは影響を受けない。

パネル側の変更は、ページ1つと設定だけである。RBAC、`zonectl`、パネルの JWT 検証は変わらない。パネルの応答ヘッダーで、iframe に読み込める相手を Grafana のホスト名だけに限る（`frame-src`）。

### 4.11 Full の対象者の編集

ログ計画 D4 は、全 tick を記録する対象を「プレイヤーID と期限の一覧」で持つと決めている。一覧は k3s では ConfigMap、i3 ではファイルとして置き、各サーバーが定期的に読み直す。この一覧を、パネルの「Full の対象者」ページから編集できるようにする（2026-11-16 確定）。

**書込み先は2つある。** 同じ一覧を、k3s の ConfigMap と i3 のファイルの両方へ書く。

| 書込み先 | 方法 | 増える権限 |
|---|---|---|
| k3s の ConfigMap | `kubectl patch` | `configmaps` の get / patch。対象は一覧の ConfigMap 1つだけに、名前で絞る（RBAC の `resourceNames`） |
| i3 のファイル | `zonectl` の新しい命令 | `full-targets get` と `full-targets set` の2命令 |

**権限を広げる範囲を絞る。**

- ConfigMap の権限は、名前を指定した1つだけに付ける。ほかの ConfigMap は読めず、書けない。create、delete、list は付けない。ConfigMap そのものは、ログ計画 P4 の配備で先に作っておく。
- `zonectl full-targets set` は、一覧を標準入力から受け取り、決まった1つのファイルにだけ書く。書き先のパスは `zonectl` の中に固定し、引数では変えられない。書込みは一時ファイルに書いてから置き換える形にし、途中で切れても壊れたファイルを残さない。
- 一覧の中身は、パネルと `zonectl` の両方で検証する。検証するのは、プレイヤーID の書式、期限が必ずあること、期限の上限、件数の上限、全体の大きさの上限である。パネルの鍵が漏れた場合でも、`zonectl` 側の検証を通る一覧しか書けない。

**画面と操作。**

- 今の一覧（プレイヤーID、期限、残り時間）を表示する。k3s と i3 の内容を両方読み、食い違っていれば警告する。
- 対象者を足すときは、期限を必ず指定する。期限のない登録はできない。期限の上限と件数の上限は、ログの量と i3 の Loki の容量から、ログ計画 P4 で決める。
- 期限が過ぎた行は、表示のうえで「期限切れ」とし、次の書込みで取り除く。
- 変更は、パネルの操作記録としてイベントに残す（§4.9）。ログ計画 D4 が求める「変更そのものをイベントとして残す」にあたる。

**片方だけ書けたとき。** 2つの書込みは1つの操作としてまとめられない。片方が失敗したら、成功と失敗をそのまま表示し、食い違いの警告を出す。パネルは自動でやり直さない。利用者がもう一度保存すると、両方に同じ内容を書き直す。i3 に届かない間は、k3s 側のサーバー（Gateway など）にだけ反映され、ZoneServer の tick の記録は始まらない。

**ログ計画に依存する点。** 一覧の形式（ファイルの書式、ConfigMap の名前とキー、i3 のファイルの場所）と、各サーバーの読み直しの処理は、ログ計画 P4 で決まる。パネル側の実装（R8）は、その後に行う。それまでは、このページは「未対応」と表示する。

**すでに作った部分への影響。** `deploy/k8s-panel/rbac.yaml` と、その検査（「ConfigMap の書込みを禁じている」ことを確かめるテスト）、`deploy/i3/zonectl` の命令の一覧は、R8 で変更する。それまでは今のままにする。

## 5. 影響

- **ローカルで一式を立てる手段がなくなる。** 代わりは E2E 用のスクリプトだけである。`docs/gantt-on-device-verification-procedure_20260916.md` はパネルでの起動を前提にしており、実機検証は全項目が未実施のまま残っている。
- **Pi が止まるとパネルも使えない。** §4.8 のとおり。
- **i3 の起動方法が変わる。** `start-zones.sh` は使わなくなる。切替時にゾーンを一度止める必要がある。
- `docs/gateway-legacy-removal-plan_20261116.md` のパネル対応は、この再設計に含まれる。
- **Grafana が外から開けるようになる。** 今の Grafana の公開範囲は確かめていない（§9）。公開ホスト名を足すと、Access と JWT 検証の内側ではあるが、インターネットから届く対象が1つ増える。Grafana の設定変更は kube-prometheus-stack の再配備になる。
- **パネル独自のプレイヤーログ検索はなくなる。** 検索は Grafana に移り、パネルにはその画面を埋め込む。ログ計画 P3 が終わるまでは、Grafana 側にもイベントが入っていないので、調べる手段は Pod と ZoneServer のログだけになる。collector は今も配備されていないので、今できていることが減るわけではない。
- **ログ計画と同じファイルを触る。** ログ計画 P0 は Gateway Legacy 撤去を先に終えるとしている。Gateway Legacy 撤去、ログ計画 P4〜P5、この再設計の R2 は、いずれも `tools/control-panel` を変更する。R2 は旧パネルを丸ごと置き換えるので、他の2つがパネルに入れた変更は R2 で消える。順序はどちらでもよいが、同時には進めない。
- Stage6 受入や player-audit の受入ツールが `local-audit-launcher.js` などを参照していないかは未確認。`tools/player-audit` はログ計画 D6 で削除されるが、それより前に R2 を行う場合は、撤去前に調べる。

## 6. 進め方

| 段階 | 内容 | 完了の確認 |
|---|---|---|
| R1 | i3：ユニットのひな形と `zonectl` を作る。標準出力の行き先は切り替えられる形にする（§4.3）。導入はユーザーが行う | `zonectl status` が4ゾーンを返す。不正な名前と未知の命令を拒否する |
| R2 | 新しい入口、`k3s.js`、`workloads.js`、`zones.js`、`data-exec.js`、画面。旧 `server.js` と撤去対象（監査まわりを含む）を消す。操作記録を1行 JSON で出す | 残したテストと新規テストが通る。`CP_AUDIT_` と AuditLog への参照がパネルに残っていない |
| R3 | `access.js`：JWT 検証、許可リスト、Host / Origin | 署名不正・`aud` 違い・期限切れ・ヘッダーなし・リスト外のメール、をすべて拒否する |
| R4 | `deploy/k8s-panel`：イメージ、RBAC、NetworkPolicy、cloudflared。CI にイメージのビルドを足す | マニフェストの検証。権限が §4.2 の表と一致する |
| R5 | README を書き直す。Cloudflare と i3 の導入手順を含める | 記述と実装が一致する |
| R6 | 実機確認 | 外部回線から Access を通って開ける。Access を通らない要求は拒否される。状態、ログ、scale、restart、drain、ゾーンの停止と起動、データ管理の読取 |
| R7 | Grafana の埋め込み：Grafana の values（JWT 認証、埋め込みの許可、`root_url`）、Tunnel のホスト名、NetworkPolicy、パネルの「検索とグラフ」ページ。R6 の後に行う | Access を通らない要求を Grafana が拒否する。パネル以外のページからは埋め込めない。Viewer で Explore と編集ができない。パネルの中に負荷のグラフが表示される |
| R8 | Full の対象者の編集：`full-targets.js`、ページ、`zonectl` の2命令、RBAC の1行。ログ計画 P4 で一覧の形式が決まった後に行う | 期限のない登録、上限を超える期限と件数、不正なプレイヤーID を、パネルと `zonectl` の両方が拒否する。ほかの ConfigMap を読めず、書けない。片方の書込みが失敗したとき、食い違いが表示される |

R2 は本番データへ書き込む経路を作り直し、R3 と R4 は認証と権限の境界を作る。R7 は Grafana の認証を変える。R8 はパネルの権限を広げる。実装とレビューを分ける。k3s への適用、i3 への導入、Cloudflare の設定は、そのつど承認を得てから行う。

### 6.1 実施状況（2026-11-17）

| 段階 | 状態 |
|---|---|
| R1〜R5 | develop にマージ済み |
| R6 | 実機で確認済み。外部回線から Access を通って開ける。Access を通らない要求は拒否される（外からは 302、クラスター内から JWT なしで直接つなぐと 401）。状態、ログ追尾、データ管理の読取、drain と undrain、ゾーンの再起動、rollout restart を確認した。scale を 0 にする操作とデータの書込みは試していない |
| R7 | パネルの「検索とグラフ」ページと、Grafana の values（`deploy/k8s-grafana-embed`）を実装済み。Grafana と Cloudflare への適用は未実施。LAN から管理者でログインする経路を残すため、`root_url`、`cookie_secure`、ログイン画面の無効化、NetworkPolicy は入れていない |
| R8 | 未着手（ログ計画 P4 の後） |

導入時に設計から変えた点と、わかったこと：

- **i3 の SSH は 10000 番**で待ち受けている。パネルに `CP_I3_SSH_PORT` を足した。
- **Access のログイン直後の転送は別サイトからの遷移になる。** パネルは、ページ本体（GET `/`）を開くトップレベルの遷移に限って `Sec-Fetch-Site` の検査を緩めた。API は緩めていない。ページの応答には `frame-ancestors 'none'` を付けた。
- **`zonectl status` は実行パスとして `zone-launch` を返す**（ユニットの `ExecStart`）。パネルの「想定外のパス」の判定は、このパスとの一致で行う。ZoneServer 本体のパスは見ていない。
- **`zonectl status` に、累積 CPU 時間、メモリ、再起動回数を足した。** 命令は 5 つのまま。パネルは 2 回の取得の差から CPU 使用率を出す。
- **§9 のうち確認できたこと。** パネルの Pod から i3 の SSH へ届く。StarterTownEast と West は、systemd への切替後は 4 ゾーンとも `zone-launch` から起動している。Grafana は `monitoring` ネームスペースの `kube-prom-grafana`（13.1.1）で、NodePort 30030 で LAN に出ており、`monitoring` に NetworkPolicy はない。

## 7. 検討した代案

| 案 | 採らない理由 |
|---|---|
| 今の `server.js` から不要部分を削る | 起動状態の変数が API 全体に入り込んでいて、差分が大きくレビューしにくい |
| パネルを Pi のホストで直接動かす | §4.2 の表のとおり、操作範囲を絞れない |
| i3 に常駐の HTTP エージェントを置く | 待受ポートと認証が1つ増える。SSH の強制コマンドなら既存の仕組みで足りる |
| ZoneServer を k3s に載せる | Pi は arm64 で、ZoneServer のビルドは x86_64。別の計画（H1）の範囲になる |
| Grafana をパネルが同じホスト名の下で中継する | §4.10 の表のとおり、Grafana の画面からパネルの API を呼べてしまう |
| Grafana を匿名（ログインなし）の Viewer で公開する | Access のポリシーを付け忘れると、プレイヤーの履歴が無認証で見える |
| ZoneManager へ port-forward でつなぐ | 長時間の port-forward は切れたときの扱いが要る。NetworkPolicy に1行足すほうが単純 |

## 8. 残っている判断

Pod にすること、i3 を systemd に変えること、Grafana を別のホスト名で出して Viewer で埋め込むことは承認済み（§1、§4.10）。下の6件も、2026-11-16 にすべて確定した。残っている判断はない。細かい値（Full の期限と件数の上限、一覧の形式、イベントの行の形式）は、ログ計画 P1 と P4 で決まる。

| # | 判断 | 推奨 | 理由 |
|---|---|---|---|
| 1 | 公開ホスト名 | 確定：`mmopanel.maiotanet.work` | 既存の `auth.` / `gw.` と同じドメイン |
| 2 | 許可するメールアドレス | 確定：ユーザー本人の1件だけ | Access のポリシーとパネルの許可リストの両方に入れる。値は設計書とリポジトリに書かない |
| 3 | Full の対象者の一覧をパネルから編集できるようにするか | 確定：パネルから編集する（推奨は「持たせない」だった） | 編集には、k3s の ConfigMap の書込み権限と、i3 のファイルを書き換える `zonectl` の命令が要る。広げる範囲は §4.11 のとおり、ConfigMap 1つと2命令に絞る |
| 4 | パネルの操作記録を Normal のイベントに含めるか | 確定：含める | 本番データを変更した操作を、プレイヤーのイベントと同じ SQL で時刻順に並べて追える。Pod のログだけだと作り直しで消える |
| 5 | Grafana の公開ホスト名 | 確定：`grafana.maiotanet.work` | パネルと同じドメインの下に置くと、iframe の中でも Cookie が送られる |
| 6 | Grafana で Explore（自由な SQL と LogQL）を使えるようにするか | 確定（2026-11-16）：Viewer のままにする | ダッシュボードの変数で足りる調べものが大半と見込む。足りなくなったら、許可リストのメールアドレスだけ Editor にする |

## 9. 確認していないこと

- StarterTownEast が動いていない理由と、StarterTownWest が別の場所から起動されている理由。
- パネルの Pod から i3（192.168.0.50）の SSH とメトリクスへ届くか。既存の NetworkPolicy は受信側の制限に見えるが、送信側の制限の有無は確かめていない。
- Cloudflare Access の料金とプランの条件、SSE が切られるまでの無通信時間。
- cloudflared とパネルのイメージを足したときの Pi の SD 容量と負荷。
- Azure 前段リレーの状態をパネルに出す必要があるか。
- Grafana を今どの経路で開いているか、どのネームスペースにあり、どの NetworkPolicy がかかっているか、版はいくつか。
- Grafana の JWT 認証が Cloudflare Access の JWT をそのまま受け付けるか（`aud` が配列で入る点を含む）。設定項目の名前は、入っている版の資料で確かめる。
- iframe の中での Access の動作（Cookie が送られるか、ログインが要るときにどう見えるか）。R7 の実機確認で確かめる。
- ログ計画の内容は計画書を読んだだけで、収集ツールや Loki の動作は確かめていない（ログ計画 §7 も未確認としている）。
- 行数や段階の見積もりは実装前の値で、測定したものではない。
