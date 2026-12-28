# SeamlessMMO システム不足・課題一覧

最終確認: 2026-12-04（develop 6876b29f）

> 調査基準日: 2026-08-25  
> 対象: `backend/`、`unity/`、`deploy/`、`.github/workflows/`、既存仕様書  
> 目的: 現在の実装に対する、修正すべき不具合・セキュリティ課題・運用上の不足・未実装機能を一か所にまとめる。

> [!NOTE]
> 第2〜10章の調査本文・数値は過去の記録として保存する。現在のコードへの再照合結果は各節冒頭と第11〜12章に記載する。過去の「現在」「未着手」「成功件数」を2026-12-04の実測と解釈しない。
> 本番サーバーは C++ (`server-cpp/`) へ移行。12月1日の本番適用は依頼元情報であり、この更新はコード・配備定義の静的照合のみ。クラスタ、CI実行履歴、Unity実描画へは接続していない。

## 1. この文書の読み方

本書では「既存仕様どおりに動かないもの」を不具合、「本番運用に必要だが仕組みがないもの」をシステム不足、「仕様上まだ提供していないもの」を未実装機能として分ける。

優先度は次の基準とする。

| 優先度 | 判断基準 |
|---|---|
| P0 | 外部公開前に必ず解消する。認証回避、認証情報漏えいなど重大な危険がある |
| P1 | 次の開発基準線で解消する。通常利用、ビルド、テスト、データ保全に直接影響する |
| P2 | 本番運用開始までに解消する。自動化、障害復旧、品質保証に影響する |
| P3 | ロードマップとして計画する。機能拡張、文書整備、品質改善に該当する |

## 2. 調査時点の検証結果

| 項目 | 結果 | 補足 |
|---|---:|---|
| Backend Release ビルド | 成功 | 警告 0、エラー 0 |
| Backend テスト | 172 / 172 成功 | `GatewayServer.Tests` |
| Backend 依存関係の既知脆弱性 | 検出なし | 推移的依存関係を含めて確認 |
| Unity コンパイル | 成功 | バッチモードの EditMode テスト実行時に確認 |
| Unity EditMode テスト | 331 / 336 成功 | 5 件失敗 |
| Unity PlayMode / E2E テスト | 未整備 | Auth、Gateway、Zone、Client を通した検証がない |

再確認用コマンド:

```powershell
dotnet build backend/gateway/GatewayServer.slnx -c Release --no-restore
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --no-restore
dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release --no-restore
dotnet list backend/gateway/GatewayServer.slnx package --vulnerable --include-transitive
```

## 3. P0: 外部公開を止める課題

### 3.1 Gateway の開発用トークンで任意ユーザーになりすませる

> 2026-12-04 再照合: 現状: C# の `GatewaySecurityOptions.cs` は残るが本番は C++ Gateway。移植統合は2026-11-24 `407a7a5f`。旧経路・永続化fallbackは撤去済み（2026-11-17 `35c9aa55`）。本番設定での拒否試験は未確認: 今回は実行していない。

**分類:** セキュリティ不具合

`backend/gateway/GatewayServer/GatewayServer.cs` では開発用トークンのフォールバックが既定で有効になっている。固定トークンと空でないユーザー ID を送ると、トークンにひも付く本人確認をせず、そのユーザー ID として認証される。

`deploy/k8s/gateway.yaml` は Gateway を `LoadBalancer` として公開するため、この状態で外部到達可能にするとアカウントなりすましにつながる。

あわせて、Gateway と Zone 間のサーバー認証にも固定文字列のシークレットがコードおよび `unity/Assets/_Server/Scripts/GatewayConnector.cs` の既定値として存在する。

**必要な対応:**

- 開発用フォールバックを設定化し、既定値を無効にする。
- Release ビルドまたはデプロイ環境で開発用認証を有効化できない検査を追加する。
- サーバー間シークレットを Secret 管理へ移し、ローテーション可能にする。
- クライアント用接続口と Zone 用接続口の認証・ネットワーク境界を分離する。
- 固定トークン、偽ユーザー ID、不正な Zone 登録を拒否するテストを追加する。

**完了条件:**

- 外部公開構成で固定の開発用認証情報が一切受理されない。
- ユーザー ID は検証済みトークンの subject からのみ決定される。
- リポジトリ、コンテナイメージ、マニフェストに実シークレットが含まれない。

### 3.2 Auth が平文 HTTP のまま外部公開される

> 2026-12-04 再照合: 現状: `deploy/k8s/auth.yaml` と Ingress / Secret 定義を C++ overlay が継承する。C++ Auth 設定実装は `server-cpp/auth/src/options.cpp`。平文外部到達不可・証明書更新の実環境試験は未確認。

**分類:** セキュリティ／デプロイ不足

`backend/gateway/AuthServer/AuthServer.cs` は任意 IP で HTTP/1 を待ち受け、`deploy/k8s/auth.yaml` は 7070 番ポートを `LoadBalancer` で公開する。調査範囲では TLS 終端を行う Ingress、Gateway、証明書設定がない。このまま遠隔利用すると、ログイン時のパスワードや発行トークンが平文区間を通る。

**必要な対応:**

- Ingress またはロードバランサーで TLS を終端し、クライアントは HTTPS のみ許可する。
- HTTP を拒否するか HTTPS へリダイレクトする。
- 認証エンドポイントへレート制限、ブルートフォース対策、監査ログを追加する。
- ログにパスワード、トークン、Cookie が出ないことを自動検査する。

**完了条件:**

- 外部から Auth へ平文 HTTP で到達できない。
- 証明書更新手順と期限監視が定義されている。
- 連続ログイン失敗を制限でき、認証試行を追跡できる。

## 4. P1: 現在の不具合と開発基準線の不足

### 4.1 クライアントの接続先が localhost 固定

> 2026-12-04 再照合: コード上対応済み: `NetworkEndpointConfig.cs` と `NetworkEndpointConfigTests.cs` が現存する。解消日・コミットは未確認: 最初の修正を今回の履歴照合では特定できていない。実接続結果は第11章参照。

**分類:** 構成不具合

`unity/Assets/_Client/Scripts/Client.cs` は Gateway のホストとポートを定数で保持し、コマンドライン上書きもユーザー名、パスワード、自動ログインだけを扱う。各クライアントシーンの Auth 接続先も `http://localhost:7070` が既定である。このため、配布ビルドから遠隔サーバーへ安全に切り替える標準手段がない。

**必要な対応:**

- Auth と Gateway の接続先を、環境別設定または起動引数から注入できるようにする。
- 開発、ステージング、本番の設定を成果物へ直書きしない。
- 本番設定では HTTPS と正式ホスト名を必須にする。
- 無効な URL、ポート、証明書エラーをユーザーへ安全に表示する。

**完了条件:**

- 同一クライアントビルドを、秘密情報を埋め込まず複数環境へ接続できる。
- localhost 以外の Auth → Gateway → Zone 接続を自動または手動試験で確認できる。

### 4.2 TagManager.asset の YAML が不正

> 2026-12-04 再照合: 過去の修復記録は第10章に保持。現在の Unity 起動ログは未確認: 本更新では Editor を起動していない。修復日・コミットも未特定。

**分類:** Unity プロジェクト設定不具合

`unity/ProjectSettings/TagManager.asset` のレイヤー一覧に不正な空要素があり、Unity が次の解析エラーを出す。

```text
Unable to parse file ProjectSettings/TagManager.asset:
Parser Failure: Expect ':' between key and value within mapping
```

Player レイヤーを追加した付近の形式が崩れているため、タグ・レイヤー設定が読み込まれない、または環境ごとに挙動が変わる可能性がある。

**必要な対応:**

- Unity Editor で TagManager を正規形式に保存し直す。
- Player レイヤーおよび既存レイヤー番号が変わっていないことを確認する。
- バッチモードでプロジェクトを開き、Parser Failure が消えたことを確認する。

**完了条件:**

- Unity の起動・テスト・ビルドログに TagManager の解析エラーがない。
- Player のレイヤー判定を直接確認するテストが成功する。

### 4.3 Unity EditMode テストが 5 件失敗

> 2026-12-04 再照合: 旧 UI は撤去済み（2026-11-19 `483f6545`）。現行は `unity/Assets/_Client/Scripts/FrostUI/` と `unity/Assets/Tests/EditMode/Frost*Tests.cs`。以下の5件は過去の失敗記録であり、現行テスト件数・成否は未確認。

**分類:** 回帰／仕様不整合

#### Haunted Village の 3 件

`unity/Assets/Editor/Tests/HauntedVillageClientSceneTests.cs` が、ソースシーンのハッシュと生成済み Client/Server シーンの同期、および Player spawn 座標を検証している。現在はソースシーンのハッシュが期待値と異なり、Client シーンの spawn 座標も期待値と一致しない。

対応時は、ソースシーンを正とするのか生成済みシーンを正とするのかを決め、シーン生成処理を再実行する。期待値だけを書き換えて同期不良を隠さない。

#### 設定カタログの 1 件

`unity/Assets/_Client/Scripts/System/ClientSettingDefinition.cs` の列挙値に `SkillSlot7Key` から `SkillSlot10Key` と `LockHudLayout` がある一方、設定カタログには定義がない。現行の Client と Backend はスキルスロット数を 6 としている。

6 スロットを正式仕様とする場合は不要な列挙値を除去する。10 スロットへ拡張する場合は、カタログ、入力 UI、保存、Client、Backend を同時に対応する。`LockHudLayout` は実装するか列挙値を除去する。

#### SettingsMenuPage の 1 件

`unity/Assets/_Client/Scripts/UI/SettingsMenuPage.cs` が EditMode 中にも `UnityEngine.Object.Destroy` を呼ぶためテストが失敗する。Play 中は `Destroy`、EditMode では `DestroyImmediate` を使うなど、実行環境に応じた破棄が必要である。

**完了条件:**

- Unity EditMode テストが 336 / 336 成功する。
- 修正対象の挙動を直接確認する回帰テストが残っている。

### 4.4 Client ビルドが無効化シーンを除外しない

> 2026-12-04 再照合: コード上対応済み: `unity/Assets/Editor/Build/BuildScript.cs` は `EnabledPaths()` を使用。最初の解消日・コミットと現行ビルド実行は未確認。

**分類:** ビルドスクリプト不具合

`unity/Assets/Editor/Build/BuildScript.cs` では Server ビルドが有効シーンだけを使う一方、Client ビルドはシーン一覧の全パスを使用する。そのため Build Settings で無効にした Client シーンもビルドへ混入する。

**必要な対応:**

- Client も有効シーンだけを列挙する。
- 有効／無効を混在させた設定で、成果物に含まれるシーンを検証する EditMode テストを追加する。

**完了条件:**

- Client と Server の双方で、無効シーンがビルド対象にならない。

### 4.5 ゲーム進行データが Gateway のメモリにしかない

> 2026-12-04 再照合: 当時のメモリのみという問題は現行構成に該当しない。`server-cpp/progress/src/database.cpp`、`normal_api.cpp`、`inventory_sql.inc` と `deploy/k8s-cpp/progress.yaml` が現在の PostgreSQL / Progress 経路。Gateway 内 SQLite 保存は撤去済み（2026-11-17 `35c9aa55`）。復元・同時更新の実環境試験は未確認。

**分類:** データ保全／アーキテクチャ不足

Status、Inventory、Quest、Guild、Skill の主要データは Gateway プロセス内の Dictionary に保持される。Auth のユーザー情報は SQLite に保存されるが、ゲーム進行データは Gateway 再起動、Pod 再配置、障害で失われる。既存の各仕様書にも「プロセス再起動で消失」と記載されている。

対象実装:

- `backend/gateway/GatewayServer/Services/StatusService.cs`
- `backend/gateway/GatewayServer/Services/InventoryService.cs`
- `backend/gateway/GatewayServer/Services/QuestService.cs`
- `backend/gateway/GatewayServer/Services/GuildService.cs`
- `backend/gateway/GatewayServer/Services/SkillService.cs`

**必要な対応:**

- 永続ストアとリポジトリ層を導入する。
- 同時更新、トランザクション、楽観的ロック、冪等性、スキーマ移行を設計する。
- Gateway 再起動後の復元、再接続、重複要求をテストする。
- 保存失敗時に成功応答を返さない。

**完了条件:**

- Gateway と Pod の再起動後も、確定済み進行データが復元される。
- 二重送信や同時更新でアイテム、報酬、スキルポイントが増殖・消失しない。

## 5. P2: 品質保証と運用の不足

### 5.1 CI が Backend のコンテナ作成・デプロイに偏っている

> 2026-12-04 再照合: 現状: C++ 専用 CI と C# 互換性試験あり。C++ CI は手動起動のみで、push の自動品質ゲートとは別。詳細は第12章。

`.github/workflows/backend-cicd.yml` はコンテナの build/push とデプロイを行うが、デプロイ前の .NET テスト、および Unity のコンパイル・テスト・ビルドを品質ゲートにしていない。ローカルで検出できた Unity の 5 件失敗や YAML 解析エラーを CI で止められない。

**必要な対応:**

- Backend の restore、Release build、test、脆弱性監査を image push 前に実行する。
- Unity のバッチモードコンパイル、EditMode テスト、Client/Server ビルドを追加する。
- テスト結果、ログ、ビルド成果物を artifact として保存する。
- 必須ジョブが失敗した場合は image push と deploy を行わない。

### 5.2 PlayMode とシステム E2E テストがない

> 2026-12-04 再照合: 現状: C# E2E と Unity PlayMode テストが存在する。C++実行ファイルへの差替え経路も存在。最新の実行結果は未確認。

現在の Unity テストは Editor 限定である。実プロセスを使う Auth → Gateway → Zone → Client の一連の経路を自動検証していない。

最低限必要なシナリオ:

- 新規登録、ログイン、期限切れ／改ざんトークン拒否
- Gateway 接続、Zone 登録、キャラクター生成
- 複数クライアント間の同期
- シームレスな Zone 移動、切断、再接続
- インベントリ、クエスト、スキル、ステータスの保存と再起動復元
- プレイヤー死亡、リスポーン、敵の再出現
- サーバー停止、タイムアウト、部分障害時のエラー処理

### 5.3 単一プロセス状態と障害復旧設計

> 2026-12-04 再照合: 現状: 本番 overlay、i3 systemd、PostgreSQL バックアップ定義・運用手順が存在する。旧 Gateway SQLite のバックアップ説明を現行 Progress 復旧に使わない。第11章参照。

Gateway と ZoneManager は実行中メモリへ状態を持つ部分が多く、単一レプリカを前提とした構成である。永続化だけでなく、複数レプリカ時のセッションルーティング、Leader 選出、重複 Zone 登録、drain 中の復旧方針が必要である。

また、ZoneManager の内部管理 API は、クラスター内部が完全に信頼できる前提に寄っている。NetworkPolicy、サービス認証、操作監査のいずれかで境界を明示する。

### 5.4 ヘルスチェックと可観測性

> 2026-12-04 再照合: 現状: `server-cpp/gateway/src/metrics.cpp`、`server-cpp/progress/src/progress_metrics.cpp`、`server-cpp/zone/src/metrics.cpp` に実装がある。監視配備・アラート発火は未確認。

プロセスが起動していることだけでなく、DB、依存サービス、Zone 接続を含む readiness を判定できる必要がある。

必要な観測項目:

- Auth/Gateway/ZoneManager/Zone の liveness と readiness
- 認証失敗率、接続数、Zone 数、移動失敗、保存失敗
- レイテンシ、タイムアウト、切断理由
- 構造化ログの correlation ID
- アラート条件と障害対応手順

### 5.5 Unity アセット警告

> 2026-12-04 再照合: 未確認: LightingData と指定4樹木を現行シーンで描画検査していない。セルシェーディングの変更だけでこの課題を解消扱いにしない。

調査時のログには次の警告がある。

- LightingData が現在の Unity／対象シーンと互換でなく、再ベイクが必要。
- 4 個の樹木アセットが Nature/Soft Occlusion 以外のマテリアルを使い、billboard またはライティングが正しくならない可能性がある。

対象樹木:

- `pine_tree_01_a_LOD0`
- `pine_tree_01_b_LOD0`
- `pine_tree_01_c_LOD0`
- `tree_small_02_2k`

シーンごとの見た目を確認して LightingData を再生成し、樹木のシェーダー／インポート設定を修正する。

## 6. P3: 未実装のゲーム機能

> 以下の表は当初の不足項目を保持する。現行では `server-cpp/zone/include/seamless/zone/skill_combat.hpp`、`server-cpp/progress/src/normal_api.cpp`、`guild_friends_api.cpp`、Frost の Quest / Skill / Party / Guild / Shop / Settings 各ページが存在し、「他は未着手」ではない。項目別の受入試験と未実装境界は未確認: 下記表の全機能を実動作照合していない。ダンジョン・ハウジングは不足ではなく撤去済み（2026-11-17 `2b1b47db`、`ee5d1f44` / `f92fb5c1`）。

以下は現在確認できる未実装範囲であり、直ちに不具合とはみなさない。優先順位と受け入れ条件をプロダクト計画で決める。

| システム | 実装済みの基礎 | 主な不足 |
|---|---|---|
| Skill | 習得、装備、クールダウンなど | ダメージ、回復、バフ、MP、詠唱、対象選択 |
| Quest | 進行、報酬、Journal の基礎 | NPC 受注、会話 UI、チェーン、デイリー更新、追跡選択、検索／並び替え |
| Inventory | 所持、装備、基本操作 | NPC ショップ、プレイヤー間取引、装備能力値の Status 反映 |
| Guild | 作成、参加、基礎管理 | 詳細権限、Guild chat、倉庫、レベル、Alliance |
| HUD / Settings | 設定メニュー、キー設定 | HUD 配置ロックの実装、Esc によるモーダル統一制御 |
| Player lifecycle | HP、死亡／リスポーンの基礎 | デスペナルティ、最終リスポーン地点、切断中死亡などの正式仕様 |

仕様の参照先:

- `docs/skill-system-spec.md`
- `docs/quest-system-spec.md`
- `docs/quest-journal-spec.md`
- `docs/item-inventory-system-spec.md`
- `docs/guild-system-spec.md`
- `docs/status-system-spec.md`
- `docs/enemy-system-spec.md`

## 7. 文書とリポジトリ品質の不足

### 7.1 unity/CLAUDE.md が現状と一致しない

> 2026-12-04 再照合: 現状: `unity/CLAUDE.md` は存在し、過去の更新記録は第10章。全文と現行ツールの完全一致は未確認。

`unity/CLAUDE.md` には CLI ビルド、テスト assembly、asmdef がない旨の記載があるが、現在は `BuildCli.cs`、複数の asmdef、Editor テストが存在する。新しい開発者や自動化エージェントが誤った前提で作業するため、現行構成へ更新する。

### 7.2 仕様書の「未実装」記述がコード変更に追従していない

> 2026-12-04 再照合: 現状: 仕様書は2026-12-04に他担当が更新中。未コミットの記述を実装の証明とはせずコードを優先する。

Status、Skill、Enemy 関連の仕様書には、現在の実装または作業ツリーと食い違う記載がある。機能を確定するときは、実装、テスト、仕様書を同じ変更単位で更新する。

### 7.3 シーン差分と末尾空白が大きい

> 2026-12-04 再照合: 当時の作業ツリーだけに関する記録。現在の他担当の未コミット文書をこの課題の未解決証拠として数えない。現在のシーン差分・全体空白検査は未確認。

現在の作業ツリーでは Haunted Village の大規模なシーン再シリアライズ差分と末尾空白が検出される。意図した Transform 変更と機械的な書式差分を分離し、レビュー可能な差分にする必要がある。

既存の未コミット変更は本調査の修正対象ではないため、本書作成時には変更していない。

## 8. 推奨する対応順序

> 以下は当初の対応順序。現時点では第11〜12章の未確認事項を再検証し、コード実装済み項目を重複開発しない。

### Phase 0: 外部公開の安全確保

1. Gateway の開発用認証を無効化する。
2. 固定サーバーシークレットを Secret 管理へ移す。
3. Auth を HTTPS 化し、レート制限と監査を追加する。
4. 外部公開マニフェストとネットワーク境界を再確認する。

### Phase 1: 開発基準線を Green にする

1. TagManager の YAML を修復する。
2. Unity EditMode の 5 件を修正する。
3. Client 接続先を環境設定化する。
4. Client ビルドの無効シーン混入を修正する。
5. Unity 警告を分類し、ビルドを阻害するものから解消する。

### Phase 2: データ保全と自動品質ゲート

1. ゲーム進行データの永続化方式を決める。
2. 移行、同時更新、冪等性、再起動復元を実装・検証する。
3. Backend と Unity の CI を必須化する。
4. Auth → Gateway → Zone → Client のスモーク E2E を追加する。

### Phase 3: 本番運用と機能ロードマップ

1. HA、障害復旧、監視、アラート、運用手順を整える。
2. 未実装ゲーム機能の優先度と受け入れ条件を決める。
3. 実装と仕様書の同期を完了条件に含める。

## 9. 全体の完了判定

本書の課題を完了扱いにするには、コード変更だけでなく次を満たす必要がある。

- P0 の認証・通信課題を外部到達環境で再検証している。
- Backend と Unity の自動テストがすべて成功している。
- 再起動、再接続、重複要求、部分障害でデータ整合性を確認している。
- CI が失敗した成果物を公開・デプロイしない。
- 実装、テスト、デプロイ設定、仕様書の内容が一致している。
- 秘密情報、デバッグ用認証、不要なシーン差分が成果物に残っていない。

## 10. 対応状況（2026-08-25 時点）

> 現行状況は第13章の対応表で更新する。この章の完了・未着手・CI実行結果・作業ツリー件数は見出しの日付に属する履歴であり、現状の判定ではない。

本書の課題に対して実施済みの変更を記録する。未着手の項目は「残作業」として明記する。

### 完了

| 項目 | 対応内容 |
|---|---|
| 3.1 Gateway の開発用トークン | `backend/gateway/GatewayServer/GatewaySecurityOptions.cs` を追加。開発用フォールバックは既定で無効になり、`GATEWAY_ALLOW_DEV_TOKEN=true` かつ `GATEWAY_ENVIRONMENT=Development` のときだけ有効。Development 以外で既定シークレット（`AUTH_TOKEN_SECRET` / `GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY`）が残っていると、待ち受け前に終了コード 78 で停止する。サーバー間シークレットは固定時間比較で照合し、不一致のゾーン登録は接続ごと切断する。 |
| 3.1 シークレット管理 | `deploy/k8s/secrets.example.yaml`（作成・ローテーション手順）を追加し、`gateway.yaml` / `fleet-zoneserver.yaml` は `gateway-secret` を参照。Unity 側は `NetworkEndpointConfig` が起動引数・環境変数から解決し、既定値のまま起動した専用サーバーは警告を出す。 |
| 3.1 ネットワーク境界 | `deploy/k8s/networkpolicies.yaml` を追加し、ZoneManager の管理 API を Gateway／ゾーンサーバー／Prometheus に限定。Auth は Ingress コントローラ経由のみ。 |
| 3.1 接続口の分離 | Gateway の UDP 待ち受けをクライアント用（既定 9050・公開）とゾーン用（既定 9051・`GATEWAY_ZONE_UDP_PORT`・非公開）の 2 ソケットへ分離した。ゾーン用ポートは Gateway からの発信専用で着信を拒否し、クライアント用ポートへ届いたゾーン登録はサーバー間シークレットが正しくても拒否・切断する。逆にゾーン用ポートでのクライアントセッション要求も拒否する。Service では 9050 だけを公開し、NetworkPolicy でも二重に塞ぐ。 |
| 3.2 Auth の平文 HTTP | `auth` Service を `ClusterIP` へ変更し、TLS 終端する Ingress（`auth-ingress`）を追加。`AuthServerOptions` が Development 以外で平文公開と開発用署名秘密を拒否する。プロセス内 TLS（`AUTH_TLS_CERT_PATH`）にも対応。 |
| 3.2 レート制限・監査 | `LoginRateLimiter`（送信元 IP とユーザー名の二重絞り込み、追跡キー数に上限）と `AuthAuditLog`（1 行 1 イベントの JSON、パスワード・トークン・Cookie を伏せ字化）を追加。 |
| 4.1 接続先の localhost 固定 | `unity/Assets/_Shared/Scripts/NetworkEndpointConfig.cs` を追加。`-authServer` / `-gateway` / `-gatewayHost` / `-gatewayPort` と `SEAMLESS_*` 環境変数で上書きでき、不正な URL・ポートはエラーとして表示する。Client・BotClient・BotSwarmSpawner・Server・GatewayConnector が同じ解決器を使う。 |
| 4.2 TagManager.asset | レイヤー一覧の不正な空要素を修復。レイヤー番号は変わらず、Player は 6 のまま。`ProjectLayerSettingsTests` で形式と番号を固定した。 |
| 4.3 EditMode テスト 5 件 | 設定カタログはスキルスロットを 6 に統一し（`SkillSlot7Key`〜`SkillSlot10Key` を削除）、`LockHudLayout` をトグルとして実装。`SettingsMenuPage` は EditMode で `DestroyImmediate` を使うよう修正。Haunted Village の 2 シーンはスポーン地点を新座標へ同期し、変換元シーンのハッシュを現状で確定した。 |
| 4.4 Client ビルドの無効シーン | `BuildScript.BuildClient` を `EnabledPaths()` に変更し、ビルドウィンドウの Client 一覧にも有効／無効チェックボックスを追加。`BuildSceneSelectionTests` で選別規則を固定した。 |
| 4.5 進行データの永続化 | Status / Inventory / Quest / Skill / Compendium / Guild を SQLite(`progress.db`) へ保存し、セッション確立時に復元する。制御パケットの応答は保存が確定するまで保留し、保存に失敗したら応答を破棄してメモリ上の状態を巻き戻す。行 `revision` による楽観的ロック、スキーマ版と移行フック、`PROGRESS_PERSISTENCE=off` での無効化、保存失敗のメトリクスを用意した。詳細は `docs/progress-persistence-spec.md`。 |
| 5.1 CI の品質ゲート | `backend-cicd.yml` に restore / Release build / 単体テスト / E2E スモーク / 脆弱性監査の `test` ジョブを追加し、`build` と `deploy` の前提にした。Unity 側は `unity-ci.yml`（EditMode テスト＋Client/Linux Server ビルド）を追加。 |
| 5.2 システム E2E テスト（backend） | `backend/gateway/E2ETests` を追加。Auth / ZoneManager / Gateway を実プロセスで起動し、本番相当の設定のまま次を通しで検証する（約 40 秒）。登録・ログイン・レート制限、改ざん／期限切れ／`dev-token`／なりすましの拒否、ゾーン登録と不正シークレットの拒否、クライアント用／ゾーン用ポートの境界、2 クライアント参加、切断通知と再接続、ゾーン間移動、Gateway 再起動後の進行復元。制御パケット定義は実ソースをリンクしており、形がずれると落ちる。詳細は `backend/gateway/E2ETests/README.md`。 |
| 5.4 ヘルスチェック・可観測性（一部） | Auth に `/healthz`（liveness）と `/readyz`（SQLite へ実際に問い合わせる readiness）を追加。Gateway・ZoneManager にも liveness/readiness プローブを設定。進行データの保存件数・保存失敗件数を Prometheus メトリクスへ出し、アラート条件を `docs/operations-runbook.md` 4 章にまとめた。認証失敗率・ゾーン移動の失敗率・切断理由・レイテンシ分布・correlation ID のメトリクス化は未着手。 |
| 5.3 バックアップと運用手順（一部） | `deploy/k8s/backup-cronjob.yaml`（`sqlite3 .backup` によるオンラインバックアップ＋`PRAGMA integrity_check` 検証＋14 世代保持）と `docs/operations-runbook.md`（起動前チェック、復旧手順、アラート条件、drain、複数レプリカ化の前提、シークレットのローテーション）を追加した。複数レプリカ化そのものは未着手。 |
| 6. 戦闘・スキル・攻撃力統合 | Gateway カタログ（skills.json）の10スキル戦闘パラメータを権威ゾーンサーバー（ServerSkillCombatSystem）へ接続し、基礎攻撃力（StatusService / PlayerCombatState）を反映したダメージ計算、被ダメージ統一パイプライン（Counter / Barrier / Guard / HP）、レベルアップ時およびスポーン時のステータス同期（PlayerCombatStatsUpdatePacket / ClientJoinPacket.Attack）を実装。EditMode（全397件合格）および Backend テスト（全402件合格）、E2E テスト（全26件合格）で回帰を固定した。 |
| 7.1 unity/CLAUDE.md | asmdef 構成・`BuildCli` の CLI・バッチモードのテスト実行・接続先の外部注入を反映して全面更新した。 |

### 残作業

| 項目 | 状況 |
|---|---|
| 3.2 外部到達環境での再検証 | Ingress・証明書・NetworkPolicy はマニフェストのみ。実クラスタでの適用と、平文 HTTP で到達できないことの確認が必要。 |
| 5.2 PlayMode テスト・Unity を含む E2E | backend の E2E は実装済み。Unity 側の PlayMode テストと、実ゾーンサーバー／実クライアントを使った移動同期・戦闘の検証は未着手。**なお実ゾーンサーバーを相手にした負荷試験（`backend/gateway/LoadTest/run-with-real-zone.ps1`）は成立しており、移動同期の経路は 380 bot 規模まで通っている。**「実クライアント」での確認だけが未着手。 |
| 5.3 複数レプリカ | バックアップ・復旧手順と制約の整理は完了（`docs/operations-runbook.md`）。**2026-09-07 に、2 台構成で壊れる箇所をコード上で全数特定した（`docs/handoff_20260906.md` §15、行番号つき）。** 「状態ストアを interface 化したのでブロッカーは外れた」という以前の評価は誤りで、実在する interface は 4 種のみ、加えて Party / Guild の ID がプロセス連番で衝突する・ギルド行が全レジストリ共通の 1 行で revision 競合する・Chat が 2 台間で届かない、が残っていた。所有権とリース・fencing・Gateway ID までは実装済み（§16）。**残りは §15 の後続 2〜6。** |
| 5.5 Unity アセット警告 | 未着手（LightingData の再ベイク、樹木 4 種のシェーダー設定）。 |
| 6 未実装のゲーム機能 | `LockHudLayout` のみ実装済み。他は未着手。 |
| 7.3 シーン差分と末尾空白 | 未着手（作業ツリーの未コミット変更のため本対応では触れていない）。 |

### 仕様書の同期（7.2）

永続化に合わせて `docs/status-system-spec.md` / `quest-system-spec.md` / `item-inventory-system-spec.md` /
`skill-system-spec.md` / `guild-system-spec.md` の「プロセス再起動で失われる」記述を実装へ合わせ、
新規に `docs/progress-persistence-spec.md` を追加した。

## 11. 対応状況の追記（2026-11-10 時点）

> 現行状況は第13章の対応表で更新する。この章の完了・未着手・CI実行結果・作業ツリー件数は見出しの日付に属する履歴であり、現状の判定ではない。

§10 は 2026-08-25 時点の記録としてそのまま残す。ここでは §10 の残作業 6 項目について、2026-11-10 時点の状態を根拠つきで記す。根拠が見つからないものは「未確認」とする。

| §10 の残作業 | 2026-11-10 時点の状態 | 根拠 |
|---|---|---|
| 3.2 外部到達環境での再検証 | 一部確認。外部の VM から Auth へ TLS 経由で登録・ログインする経路は 8/8 で確認済み。平文 HTTP で到達できないことは未確認 | `docs/home-hosting-h3-azure-relay-plan_20261029.md` §11（2026-11-09 のリハーサル）、`deploy/k8s/auth-ingress-public.example.yaml` |
| 5.2 PlayMode とシステム E2E | 一部あり。backend の E2E は CI の `test` ジョブで実行される。Unity の PlayMode は asmdef とテストが存在するが、実ゾーンと実クライアントでの移動同期・戦闘の検証結果は未確認 | `.github/workflows/backend-cicd.yml`、`unity/Assets/Tests/PlayMode/Seamless.Tests.ZoneAudit.PlayMode.asmdef`、`unity/Assets/Tests/DebugClient/ClientDebugPlayModeTests.cs` |
| 5.3 複数レプリカ | 一部。2 台構成で壊れる箇所の全数特定と、最小の一歩まで。複数レプリカ化そのものは未完 | `docs/handoff_20260906.md` §15 と、同文書の進捗表（行 105） |
| 5.5 Unity アセット警告 | 未確認。LightingData の再ベイクと樹木のシェーダー設定に対応するコミットは、件名の検索で見つからなかった | `git log` の件名検索（2026-11-10） |
| 6 未実装のゲーム機能 | 記述が古い。`LockHudLayout` 以外に、冒険・ダンジョン・戦闘（攻撃力とスキル効果）が develop に統合されている。残りの P3 項目の状態は未確認 | develop の冒険・ダンジョン関連コミット 88 件（件名検索）、`a3525646 feat(combat)` |
| 7.3 シーン差分と末尾空白 | 未解決。作業ツリーに追跡ファイル 71 件の未コミット変更が残り、シーン差分を含む。末尾空白の検査は未実施 | `git status`（2026-11-10 時点。ワークツリーの状態は文書化されず、持ち主が確認する） |

## 12. CI とデプロイの状態（2026-11-11 時点）

> 現行状況は第13章の対応表で更新する。この章の完了・未着手・CI実行結果・作業ツリー件数は見出しの日付に属する履歴であり、現状の判定ではない。

是正の統合（pull request #18〜#25）の後の状態。実行して確かめたものだけを書く。

| 項目 | 状態 | 根拠 |
|---|---|---|
| push でのデプロイ | 止まっている。`backend-cicd` の `build` と `deploy` は、リポジトリ変数 `AUTO_DEPLOY` が `true` のときだけ走る。変数は未設定で、`develop` への push では `test` だけが走る。手動起動（`workflow_dispatch`）ではデプロイできる | `.github/workflows/backend-cicd.yml`、#18 のマージ後の実行（`build` と `deploy` がスキップ） |
| backend のテスト | `backend-cicd` の `test` が、単体・Progress・Auth・移行、AuditLog と ZoneManager、E2E を実行する。AuditLog の証跡に依る 3 ステップ（bcrash、bfilesystem、bprobe）は、runner に環境変数 `AUDIT_STAGE6B_ROOT` がないと実行されず、「NOT run」の通知を出す。変数は未設定で、この 3 ステップは実行されていない | #22、`.github/workflows/backend-cicd.yml` |
| backend のテストの安定性 | 間欠的な失敗があり、調査中。#22 の後、`develop` の `backend-cicd` は続けて赤になった。落ちたのは毎回 1 件で、E2E の `UnityAuthSessionE2ETests.LegacyGateway_RejectsV2SessionHello`（ZoneManager への登録が gRPC `Unimplemented`）か、AuditLog の `QuarantineManagementLocalCliTests` の 1 件（同じジャーナルに対する 2 回目の CLI 呼び出し）。同じコミットでも落ちるテストが変わる。手元では再現しない。原因は未確定で、失敗時に原因を絞る診断を #25 で入れた。直してはいない | #22、#24 のマージ後の実行、#25 |
| 制御パネルのテスト | `control-panel-ci` が pull request と `develop` への push で全件を実行する | #21 |
| Unity の EditMode とビルド | CI で実行されていない。`unity-ci` は Unity のライセンスの Secrets が未設定のとき、`EditMode tests` と `build` をスキップする | `.github/workflows/unity-ci.yml`、`develop` の実行（`check license secrets` だけ成功） |
| 接続キーの検査 | `unity-ci` の `connection key scan (no license)` が、追跡されているシーンとプレハブに開発用以外の `gatewayConnectionKey` がないことを確かめる。Unity もライセンスも要らない。ビルド時に接続先とキーを注入する経路は、まだない | #23、`.github/scripts/check_connection_key.py`、`unity/CLAUDE.md` |
| k8s のマニフェスト | securityContext の強化と PostgreSQL のバックアップ CronJob がリポジトリに入った。クラスタには適用していない。バックアップと復元の試験も未実施 | #24、`docs/operations-runbook.md` |
| 作業ツリー | 未解決（§11 の 7.3 と同じ）。追跡ファイル 70 件の未コミット変更が残る（2026-11-11 の `git status`） | `git status` |

## 13. 現行コードへの再照合（2026-12-04）

第10〜12章は各日付時点の証跡・残件を保存した履歴であり、次の表がそれらを更新する。解消日が特定できないものは推測で埋めない。

| 元の残件 | 現行の状態・根拠 | 残る確認 |
|---|---|---|
| §10/11 外部TLS | `deploy/k8s-cpp/` が Auth Ingress を継承。本番overlay追加は2026-12-01 `a4c45906` | 未確認: 平文HTTP拒否・証明書期限監視を実環境で試験していない |
| §10/11 PlayMode・E2E | `unity/Assets/Tests/PlayMode/`、`backend/gateway/E2ETests/`、`deploy/test-cpp-images.ps1` が存在 | 未確認: 最新の実Unityクライアントでの移動・戦闘の通し結果 |
| §10/11 複数Gateway | `server-cpp/gateway/src/stores_redis.cpp` の session ownership / Redis と social guild 実装あり。2026-09の「最小の一歩のみ」を現状の結論にしない | 未確認: 全共有状態の2台同時試験、現在の稼働レプリカ数。実装だけでHA完了としない |
| §10/11 アセット警告 | 旧4樹木・LightingData の課題は保持 | 未確認: 再ベイク・見た目の実確認 |
| §10/11 ゲーム機能 | Frost UI 切替・旧UI撤去済み（2026-11-19 `483f6545`）。戦闘・ソーシャル・進行処理はC++に存在 | 未確認: §6の個別不足すべての受入結果。ダンジョン等は撤去済みとして扱う |
| §10/11 作業ツリー | 当時の未コミット件数は履歴値 | 未確認: 当時の変更の個別解消日・コミット。今回の並行文書更新とは別 |
| §12 C# CIの不安定性 | `.github/workflows/backend-cicd.yml` と C# E2E は残存。C++ CIも同E2Eを利用 | 未確認: 当時の間欠失敗の最終解消コミットと最新実行結果 |
| §12 CI / 自動配備 | `server-cpp-ci.yml` は `workflow_dispatch` のみ。CTest、4サービスimage build、C# E2E差替えを定義。C++稼働中は旧C# CDを無効に維持する必要あり（`deploy/CPP-CUTOVER-PROD.md`） | 新たな運用課題: C++のpush時自動品質ゲートは定義されていない。旧workflow有効状態・AUTO_DEPLOY実値は未確認 |
| §12 Unityライセンス・接続キー | `unity-ci.yml` と `.github/scripts/check_connection_key.py` は現存 | 未確認: 現在のSecrets、最新CI結果、配布ビルドでの注入結果。過去の未設定を現状と断定しない |
| §12 k8s適用・バックアップ | `deploy/k8s-cpp-prod/kustomization.yaml` は4イメージdigest固定。現行pinは2026-12-03 `6876b29f` / `0a0a77a4` | 未確認: 実Pod digest、PostgreSQLバックアップ・復元実試験 |
| ゾーン転送復旧 | 途中logout修正（2026-12-01 `f7c73760`）、中断switch引継ぎ（2026-12-02 `b1f32ae0`）、旧offer所有権失効修正（2026-12-03 `3b43b98f`）を統合済み | 未確認: この更新では再現試験を実行していない。統合を本番受入完了と同一視しない |

運用配置は、制御パネルが `deploy/k8s-panel/`（Pi k3s、i3操作はSSH）、gamelogが `deploy/i3/gamelog/` と `deploy/i3/loki/`。旧AuditLogサービスは撤去済み（2026-11-17 `092f16ff`）であり、第12章のAuditLog試験ステップは歴史的記録として扱う。

本更新でテスト、ビルド、クラスタ適用は実施していない。第2章・第10章の合格件数は過去の報告値であり、現行C++移行後の成功件数ではない。
