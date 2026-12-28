# SeamlessMMO

最終確認: 2026-12-04（develop 6876b29f）

権威サーバー型マルチプレイの統合モノレポ。Unity クライアント、C++20 製の本番サーバー、互換性の参照実装・検証基盤である .NET バックエンドを 1 リポジトリで管理する。

本番は `server-cpp/`（12月1日適用済みとの依頼元情報）。配備定義は `deploy/k8s-cpp-prod/`（Pi k3s の Auth / ZoneManager / Progress / Gateway）と `deploy/i3-cpp/`（i3 の Zone）。この更新では実環境の稼働バイナリ・台数は未確認。詳細は [deploy/README.md](deploy/README.md) と [本番切替手順](deploy/CPP-CUTOVER-PROD.md) を参照。

## 構成

```
SeamlessMMO/
├── unity/      Unity 6000.3 クライアント（Frost UI）、C# Zone の参照実装・テスト
│               → Unity Hub では unity/ をプロジェクトとして開く
├── server-cpp/ C++20 本番サーバー（auth / zonemanager / progress / gateway / zone）
├── backend/    .NET 10 参照実装・互換性検証・移行ツール
│   ├── gateway/   サーバー本体とテスト（下の表）
│   ├── Protos/    gRPC のスキーマ（`.proto`）
│   ├── Shared/    サーバー間で共有するコード（認証トークンの符号化、進行データのスキーマ、構造化ログなど）
│   └── generate-unity-protos.ps1  Unity 側の gRPC コード生成
├── deploy/     k8s マニフェスト（Pi・マルチGateway・運用パネル・Grafana 埋め込み）、i3・Agones・edge-relay・gamelog・Windows runner の構成と検証スクリプト
├── tools/      運用・開発ツール（索引は tools/README.md）
├── docs/       仕様・運用手順・計画（索引は docs/README.md）
└── .github/    CI/CD（server-cpp-ci、backend-cicd、unity-ci、control-panel-ci、deploy-config-ci、edge-relay-a3-apply、stage7-public-expose）
```

### server-cpp/ の本番プロジェクト

| モジュール | 実行ファイルと役割 |
|---|---|
| `auth` | `seamless-auth`: 認証・SQLite |
| `zonemanager` | `seamless-zonemanager`: ゾーン割当・管理 |
| `progress` | `seamless-progress`: PostgreSQL を正本とする進行データ |
| `gateway` | `seamless-gateway`: LiteNetLib 互換 UDP 中継・remote Progress・Redis 共有状態 |
| `zone` | `seamless-zone`: 権威ゲーム処理・world-pack・outbox |
| `common` / `lnl` / `netpacket` / `gameshared` | 通信・符号化・共通処理 |

CMake target と実装は `server-cpp/CMakeLists.txt` と各モジュールを参照。ビルドは [server-cpp/README.md](server-cpp/README.md)、Zone の素材契約は [WORLD_PACK.md](server-cpp/zone/WORLD_PACK.md) に記載。

### backend/gateway/ のプロジェクト

以下は C# の参照実装・テスト・運用移行ツールとして残る。本番サービスの起動対象一覧ではない。`backend/Protos` は C++ と Unity が共有する契約であり、削除対象ではない。`deploy/test-cpp-images.ps1` と `server-cpp-ci.yml` は既存 C# E2E の起動対象を C++ に差し替えて互換性を検証する。旧 C# Docker / k8s 定義は切替前構成・復帰用に残るが、稼働中の C++ に旧 `backend-cicd` を重ねて適用しない。

| プロジェクト | 役割 |
|---|---|
| `AuthServer` | 認証（gRPC-Web + SQLite、port 7070） |
| `GatewayServer` | ゲートウェイ（LiteNetLib の UDP 中継、進行サービスへの gRPC クライアント） |
| `ZoneManagerServer` | ゾーン管理（gRPC、port 7060） |
| `ProgressServer` | 進行データ（ユーザー単位の進行状態。正本は PostgreSQL） |
| `ProgressDomain` | Gateway と Progress が共有する進行ドメイン（カタログの指紋、復旧時の権威キー） |
| `ProgressSchemaMigration` | 進行データベースのスキーマ移行ツール |
| `LegacyProgressMigration` | 旧形式の進行・ギルドデータを正規スキーマへ取り込む移行と切替 |
| `DevUdpRelay` | 開発用の UDP 中継（遅延・損失を注入できる） |
| `LoadTest` | 負荷試験ハーネス |
| `E2ETests` | Auth → Gateway → Zone を実プロセスで起動するスモーク試験 |
| `*.Tests` | 各プロジェクトの単体テスト |

### tools/ の主なもの

| ツール | 内容 |
|---|---|
| `control-panel` | Node.js の遠隔運用パネル（Pi k3s で稼働する構成。i3 は SSH 経由で操作、監視・ログ） |
| `QuestCatalogValidator` | クエストカタログ（`quests.json`）の検証 |
| `xml-docs` | C# の XML コメントから API サイトを生成 |
| `blender` | 家屋モデルの自動生成（Unity 用 FBX） |
| `admin-build` | 管理ワールドの保存版からクライアントと専用サーバーをビルドする worker（デプロイはしない） |
| `startertown-stage5` / `startertown-stage6`、`run-*-e2e.ps1` | StarterTown・冒険の受入試験 |

ソリューションは `backend/gateway/GatewayServer.slnx`（C# 参照実装と単体・E2E テスト。C# 側を Visual Studio で開く場合に使用）。

旧 `SeamlessServer`（Unity）と `GatewayServer`（.NET）の 2 リポジトリを、両方の git 履歴を保持したまま統合したもの。文書の索引は [docs/README.md](docs/README.md) を参照。

