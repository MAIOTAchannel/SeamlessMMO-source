# 制御パネル: カード UI とコンポーネント別の実行場所 (2026-09-24)

前提: [control-panel-placement_20260924.md](control-panel-placement_20260924.md) / [control-panel-launch-args_20260924.md](control-panel-launch-args_20260924.md)。

## ユーザー確認済みの判断

1. UX を優先する。上部の「バックエンド実行場所」は削除し、**各サーバーのカードが自分の実行場所を持つ**。
2. サーバー運用画面は、表の行ではなく**カード一覧**にする。見出しで「バックエンド / ZoneServer / Client」に分ける。
3. バックエンドも**環境をまたいで混在できる**ようにする（例: このPCの Gateway → k3s の ZoneManager / Redis）。このため README §6 の安全制約を、下の「安全制約の変更」の範囲で緩める。

## カードの内容

どのカードも同じ構成にする。

- **見出し**: 状態の点（稼働 / 停止 / 起動中 / エラー）、サーバー名、稼働数。
- **実行場所**: セグメントボタンで選ぶ。
  - バックエンド: `Local` / `Docker` / `k3s` / `使わない`
  - ZoneServer: `Player` / `Editor` / `Docker`（TestScene のみ）/ `使わない`
  - Client: `Player` / `Editor` / `使わない`
  - 選べない選択肢は薄く表示し、ホバーで理由を出す。例:「Docker の Progress はポート公開がないため、このPCから接続できません」。
- **接続先**: 依存先ごとに1行で表示する。例: `→ ZoneManager: k3s (SSH トンネル)`、`→ Redis: Local :6379`。依存先が「使わない」、または接続できない組み合わせのときは、赤字で理由を表示し、起動ボタンを押せなくする。
- **引数**（ZoneServer / Client）: チップ表示（`-metricsPort 11000 ×`）。「＋ 引数」で選択肢を開いて追加し、チップ内の数値をその場で編集する。保存・検証は現行と同じ。
- **操作**: 起動 / 停止 / 再起動 / ビルド。実行場所に応じて、ローカルプロセス・Docker・k3s の操作に振り分ける。
- **詳細**: 折りたたみで、PID・負荷・ログ・ビルドの鮮度・k3s の Ready 数などを出す。
- ZoneServer はシーン数が多いので、カードを小さめにしてグリッドで並べる。見出し行に「配置済みの全ゾーンを起動 / 停止」と「ZoneServer 全体をビルド」を置く。
- 画面上部の一括操作は「配置済みを起動 / 停止」「デバッグ一括起動」だけにする。Docker / k3s のバックエンドは、一括操作の対象外（現行どおり）。

## 実行場所と接続のルール

依存関係:

- ZoneManager → Redis
- Gateway → ZoneManager, Redis, Progress
- Progress → PostgreSQL
- ZoneServer → ZoneManager, Gateway
- Client → Auth, Gateway
- 共有する秘密値: Auth ↔ Gateway（トークン）、Gateway ↔ ZoneServer ↔ ZoneManager（接続キー・lease）、Gateway ↔ Progress。

**このPC（Local）で動くサーバー**は、依存先がどこにあっても、到達手段があれば接続できる。

| 依存先の場所 | 接続方法 |
|---|---|
| Local | 127.0.0.1 の既定ポート |
| Docker | Compose が公開しているポート（ZoneManager 7060、Auth 7070、Gateway 9050）。Redis / PG は、パネルが管理するローカルのコンテナ（現行と同じ）。**Docker の Progress はポートを公開していないので接続できない**（Compose の変更は対象外）。 |
| k3s | SSH と `kubectl port-forward` を2段にしたトンネル（現行の ZoneManager / Auth と同じ方式）を、Redis 6379、PostgreSQL 5432、Progress 7080 に広げる。 |

**Docker / k3s で動くサーバー**は、配線がマニフェストで固定されている。そのため、依存先は次の場所に限る。

- k3s のサーバー: 依存先も k3s。
- Docker Compose のサーバー: ZoneManager / Gateway / Progress / Auth は Compose 内。Redis / PG は、パネルが管理するローカルのコンテナ（Local 扱い）。

このルールに合わない組み合わせは、カードに理由を表示して起動を拒否する（例: k3s の Gateway と Local の ZoneManager）。

### 秘密値の出どころ（1本化）

- 構成に k3s のサーバーが1つでもあれば、k3s の Secret を使う。ローカルの子プロセスにも、Docker Compose の環境変数にも、同じ値を渡す。
- k3s のサーバーが1つもなければ、現行どおりパネルが生成した値（`clusterSecrets`）を使う。
- 秘密値の出どころが変わったら、稼働中のサーバーはそのまま動かし続け、カードに「再起動が必要」と表示する。

### ZoneServer の登録先と Gateway の選択

- ZoneServer は、ZoneManager の場所に従う（現行の `getK3sZoneServerEnv` / Docker / Local の方式を、ZoneManager の場所で選ぶ）。広告アドレスは、Gateway の場所から見て到達できるものを使う（k3s・Docker・Local で現行の設定を流用する）。
- Client は、Auth の場所と Gateway の場所を別々に解決する。

## 安全制約の変更（README §6 を更新する）

追加で許可する操作:

- **Secret の読取**: 起動時の子プロセスに注入する用途に限り、次のキーを読む。
  - `auth-secret/AUTH_TOKEN_SECRET`
  - `progress-secret/PROGRESS_SERVICE_SECRET`
  - `progress-secret/PROGRESS_POSTGRES_CONNECTION_STRING`（ホストとポートをトンネル先へ書き換える）
  - `gateway-realtime-secret/REDIS_CONNECTION_STRING`（同上）
  - `zone-outbox-lease-secret/VALIDATOR_SECRET`
  
  既存の5キーはそのまま使う。値を API・ログ・引数・ディスクへ出さない方針は変えない。
- **ConfigMap の読取**: `progress-ca` の `ca.crt`（公開証明書）。このPCの Gateway が k3s の Progress の TLS を検証するために使う。一時ディレクトリへ書く（秘密ではない）。
- **port-forward の対象**: `svc/redis:6379`、`svc/progress-postgres:5432`、`svc/progress:7080` を追加する。Pi 側は loopback に限り、パネルが管理する。
- 次の操作は、**引き続き行わない**: `apply` / `delete` / `set image` / Secret の書き込み / 任意の exec（データ管理の既存の exec は除く）。

## サーバー側の変更

- `currentTarget` を廃止し、`placements` をバックエンドの6キーにも広げる。既定値は Local。
- `/api/target` の切替 API と、ヘッダーの select は削除する。
- 各種の既存処理は、対象コンポーネントの placement から場所を決める。
  - Docker / k3s の状態取得（poll）は、どこかのカードが docker / k3s を選んでいる間だけ動かす。
  - データ管理は、Redis / PostgreSQL / Auth のカードの場所に従う。データ管理の画面では、どの場所の DB を見ているかを表示する。
  - 通信表示は、コンポーネントごとの場所で収集元を選ぶ。
- 既存の `/api/target/*`（Docker / k3s のワークロード操作）は、カードの操作から内部で呼ぶ。「k3s ワークロード管理」「Docker コンテナ」の表カードは詳細の折りたたみへ移すか、削除する。
- 起動処理の直列化（launchLock）、稼働中の配置変更の拒否、起動引数の機能は維持する。

## 段階分け

1. **P1: UI と配置モデル**
   - カード UI を作り、上部の実行場所を削除する。バックエンドごとの placement を持たせる。
   - 接続ルールの判定と、理由の表示を入れる。
   - Local / Docker / k3s を混在させたときの、Local のバックエンドの env 解決を作る（k3s のトンネル追加と Secret の追加読取を含む）。
2. **P2: 周辺機能の追随（完了）**
   - part 1: データ管理・デバッグ一括起動・Docker/k3s クラスター操作テーブルを、コンポーネント別の実行場所に対応させた。
   - part 2: 通信表示（Gateway/Auth/ZoneManager/Progress をそれぞれのカードの実行場所から計測）、k3s Redis/PostgreSQL/Progress トンネルの遅延確立と不要時の自動クローズ、Docker Compose ホストのサービスの「秘密値の出どころ」に基づく再起動要否判定、劣化プロキシの転送先の Gateway カード追随（ユーザー明示指定時を除く）を実装した。
   - `currentTarget`（パネル全体の代表環境という派生値）・`recomputeLegacyTarget`・`rejectStaleTarget`・SSE/UI の `target` / `state.target` は、置き換え先（各カードの `placement` と行単位の `expected` 一致確認）が揃ったため撤去した。README を更新済み。

## 検証

- 接続ルールの判定表を単体テストする（全組み合わせを表で回す）。
- env 解決を単体テストする（k3s の Secret のスタブ、トンネル先への書き換え）。
- ブラウザーで表示を確認する（カード、セグメント、理由の表示、引数チップ）。
- k3s への実接続は SSH が必要になる。読み取り（Secret の読取とトンネルの確立）までは確認し、実際のゲームの起動確認は利用者に依頼する。
