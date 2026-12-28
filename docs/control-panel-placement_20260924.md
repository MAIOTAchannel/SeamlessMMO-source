# 制御パネル: コンポーネント単位の実行場所選択 (2026-09-24)

## 目的

現状の「ターゲット（local / docker / k3s）」はパネル全体を1つの環境へ切り替える方式で、
「DebugScene の ZoneServer はこのPCで動かし、K3s の ZoneManager / Gateway に接続する」のような
構成が、画面上どの行がどこで動き、どこへ接続するのか分かりにくい。
これを **コンポーネントごとに実行場所を選び、接続先は依存先の実行場所から自動決定する** 方式へ変える。

## 確定した判断（ユーザー確認済み）

1. 選択方式は「実行場所を選ぶ」。接続先は依存先の実行場所から自動決定し、成立しない組み合わせは UI で理由を示して起動を拒否する。
2. 環境をまたいで接続できるのは **このPCで動かす ZoneServer / Client のみ**。
   Gateway / Auth / Progress / ZoneManager / Redis / PostgreSQL は同じ環境内でしか配線できない
   （Docker Compose・k3s マニフェストの配線は固定で、パネルから apply / set env しない）。
   README §6 の安全制約（k3s で許可する操作、読取る Secret キー）は **変更しない**。

## モデル

### バックエンド実行場所（1つ）

Redis / PostgreSQL / ProgressServer / ZoneManager / AuthServer / Gateway は「バックエンド」グループとして
実行場所を 1 つ持つ: `local` / `docker` / `k3s`。

- 既存の `currentTarget` をそのまま「バックエンド実行場所」として使う（API の `target` 名・`/api/target/*`・データ管理・通信表示の既存挙動は維持）。
- ヘッダーの表示ラベルを「ターゲット」→「バックエンド実行場所」に変更。切替ルール（処理中は拒否、既存サーバーは停止しない）は現行どおり。

### 行ごとの実行場所

| 行 | 選べる実行場所 | 接続先（自動） |
|---|---|---|
| Redis / PG / Progress / ZM / Auth / Gateway | バックエンド実行場所に従う（行ごとの選択なし、バッジ表示） | 同じ環境内 |
| ZoneServer [シーン] | `このPC (Player)` / `このPC (Editor)` / `docker` ※ / `起動しない` | バックエンド実行場所の ZoneManager / Gateway |
| Client | `このPC (Player)` / `このPC (Editor)` / `起動しない` | バックエンド実行場所の Auth / Gateway |

※ `docker` の ZoneServer はバックエンドが docker のとき、Compose の `zoneserver` サービス（profile `zoneserver`、TestScene 固定イメージ）に対応するシーン行だけ選べる。
k3s には ZoneServer ワークロードが無い（Pi は arm64 のため ZoneServer は PC で動かす）ので、k3s では `このPC` のみ。

既存の per-row `launchModes`（player / editor）とチェックボックス選択を、この「実行場所」選択に統合する
（`起動しない` = 一括起動の対象外）。個別の起動・停止ボタンは残す。稼働中の行、および起動処理中（個別・一括・デバッグ一括の起動はパネル内で直列化し、待機中を含む）は配置変更を 409 で拒否し、UI の select も無効化する。

### 各行の表示

各行に「実行場所」バッジ（または select）と「接続先」表示を出す。例:

- `ZoneServer [DebugScene]` — 実行場所: このPC (Editor) — 接続先: k3s ZoneManager (SSH トンネル 127.0.0.1:17060) / 広告アドレス 192.168.0.x
- `Client` — 実行場所: このPC (Player) — 接続先: k3s Auth (127.0.0.1:17070 トンネル) / Gateway 192.168.0.71:9050
- `Gateway` — 実行場所: k3s — (操作: 起動 / 停止 / 再起動は既存のワークロード API)

接続設定が確立できない場合（例: `CP_K3S_ZONE_ADVERTISE_HOST` 未設定、Docker 未起動）は行に理由を表示し、起動ボタンを無効化する。
ここで Secret 値・接続キーを API やブラウザーへ出さない（既存方針どおり）。

## バックエンド実行場所ごとの挙動

### local（現行の local ターゲット）
- カタログのバックエンド行はローカルプロセス / パネル管理の Redis・PG コンテナ。現行挙動を維持。`legacy` プロファイルでは従来どおり Redis / PostgreSQL / ProgressServer 行を出さない。

### docker
- バックエンド行は Compose サービス（zonemanager / progress / auth / gateway）と、パネル管理の Redis / PG コンテナ（Compose は host.docker.internal 経由で接続する現行構成）。
  行の起動・停止・再起動は既存の `/api/target/start|stop|restart`（docker）へ振り分ける。**ローカルの .NET バックエンドを同じポートで起動しない**（現状は docker ターゲットでもローカルのバックエンド行が出てポート衝突し得る。これを解消する）。
- このPCの ZoneServer: 秘密値は `clusterSecrets`（Compose に渡しているのと同じ値）、`ZONEMANAGER_ADDRESS` / `ZONE_OUTBOX_LEASE_ADDRESS` は `http://127.0.0.1:7060`（Compose が公開）。
  コンテナ内 Gateway からこのPCの UDP へ到達させるため `ZONE_ADVERTISE_HOST` を渡す。値は新設の `CP_DOCKER_ZONE_ADVERTISE_HOST`（IPv4/IPv6 リテラル必須、既存の `isExplicitK3sAdvertiseHost` と同じ検証。未設定なら起動拒否し理由表示）。推測・自動検出はしない。
- このPCの Client: `SEAMLESS_AUTH_SERVER=http://127.0.0.1:7070`、`SEAMLESS_GATEWAY=127.0.0.1:9050`（プロキシ時は :9055）、`GATEWAY_CONNECTION_KEY=clusterSecrets.gatewayConnectionKey`。
  Compose の Auth が HTTP で応答するかは実起動で確認が必要（README 記載どおり Docker Compose 一式の実起動は未検証）。確認できなければその旨を行に表示し、断定しない。
- `docker` 実行場所の ZoneServer 行: `startDockerService('zoneserver')` 相当（`--profile zoneserver`）。既存の Docker 管理 API に zoneserver が無ければ最小限で追加。

### k3s（現行の k3s ターゲット）
- バックエンド行はワークロード（既存の scale / rollout restart API）。表示をカタログへ統合し、既存の「クラスター操作」テーブルも当面残してよい。
- このPCの ZoneServer / Client: 現行の `getK3sZoneServerEnv` / `getK3sClientConnectionConfig` をそのまま使う。

## 一括起動・デバッグ一括起動

- 「配置済みを起動 / 停止」は「実行場所が `起動しない` 以外」の**ローカル管理行**を依存順（DB → サーバー → ゾーン → クライアント、停止は逆順）で操作する。Docker / k3s の `remoteManaged` バックエンド行はクライアント側とサーバー側の両方で除外し、既存の Docker / k3s 全体操作または各行の起動・停止・再起動だけが操作する。
- 既存の `/api/launch/debug-smart`（稼働中のバックエンドを検出して未稼働の ZoneServer / Client を起動）は、各行の実行場所を尊重するよう変更する（`起動しない` のシーンは起動しない）。

## サーバー状態・API

- サーバーに `placements` 状態を追加（シーン・Client の実行場所）。永続化はしない（パネル再起動で既定値へ）。既定値は現行挙動と同等: ZoneServer 行は `このPC (Player)`（未ビルドなら Editor）、Client は `このPC (Player)`。
- `POST /api/placement { key, placement }` を追加。検証: key はカタログに存在、placement はその行の選択肢に含まれる。処理中（busy）は拒否。既存の stale target 拒否（`rejectStaleTarget`）と同じく、リクエストに `target` を含めて現在値と違えば 409。
- カタログ項目に `placement`, `placementOptions`, `connection`（表示用の文字列。秘密値を含めない）, `connectionError`（起動不可の理由）を追加。
- `/api/launch` は `launchMode` 省略時に行の placement を使う。互換のため `launchMode` 指定も受け付ける。

## 対象外

- Gateway / Auth / Progress / ZM / Redis / PG の環境またぎ（例: ローカル Gateway → k3s Redis）。
- k3s マニフェスト・Compose ファイルの変更、Secret 読取キーの追加。
- 実行場所選択の永続化。

## 検証

- 既存テスト: `node --test tools/control-panel/*.test.js tools/control-panel/tests/*.test.js` が通ること。
- 追加テスト（`tools/control-panel/tests/placement.test.js` 等）:
  - placement 検証（不正 key / 不正 placement / k3s で docker 選択 → 拒否）。
  - docker バックエンドの ZoneServer env: `ZONE_ADVERTISE_HOST` 未設定で拒否、設定時に 127.0.0.1:7060 と clusterSecrets を使う。
  - docker バックエンドの Client 起動設定（auth / gateway / proxy）。
  - docker / k3s バックエンドでカタログにローカル .NET バックエンドの起動行が出ない（実行場所バッジのみ）。
  - 一括起動が `起動しない` の行を除外すること。
- 表示確認: パネルを起動し、local / docker / k3s の各実行場所でカタログ行・バッジ・接続先表示を確認（ブラウザー）。
- 実機の k3s 接続（ZoneServer 登録・Client ログイン）は SSH 到達と `CP_K3S_ZONE_ADVERTISE_HOST` が必要。実施できなければ未実施として報告。
