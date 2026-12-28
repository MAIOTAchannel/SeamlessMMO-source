# 通常進行 Stage 2 の検証記録

## 対象と状態

通常所持品の8操作（使用、破棄、作成、採集、装備、解除、購入、売却）を、取引と同じ PostgreSQL のユーザー単位ロック・revision・操作番号で確定する実装を対象とする。通常セッションの開始所持品は出荷カタログの Gold 100 / potion_small 3個で、既存ユーザーを再seedしない。

本記録は Progress API の実装・検証である。Gateway/Unity の通常進行経路の全面切替、Quest/Skill/Zone event、旧データの適用、運用Ready切替は後続段階であり、この結果だけで「通常ゲームの成功表示後の巻き戻りを防止した」とは扱わない。Solによる独立レビューでStage 2の範囲を承認済み。レビュー担当もカタログ境界試験17件を独立再実行して成功を確認した。

## 保存境界

- 成功と業務拒否の結果は、資産・revision・共有操作番号と同じtransactionで記録し、COMMIT後に応答する。通信/DB失敗は未確定応答として同じキーでの再送を求める。
- 各要求で共有InventoryServiceへ状態を読み込み、結果をDBへ保存する。失敗した要求のメモリ状態を次の要求へ持ち越さない。
- 装備移動はstack UUIDを維持する。両表の遅延制約とUUID単位transaction lockにより、inventoryとequipmentへの重複確定を拒否する。
- 採集の2秒待機期限は成功transactionでDB時刻から保存する。期限切れ行は成功採集時に同ユーザー分を削除する。固定の3採集地点により1ユーザー最大3行。再起動しても期限を保持する。
- 図鑑登録は作成結果と採集結果の初発見時のみ行い、購入による発見は追加しない。

## カタログと稼働可否

Progress専用の起動時検証は、定義版・取引可否の明記、非負価格、開始Gold上限、開始stack上限と24枠上限、enumの定義値を必須とする。旧Gateway向けの共有parserの既定値/補正互換を、そのままcanonical入力として受理しない。

起動時に既存の所持品・装備・発見済みアイテムを1つのDB snapshotで全件検証する。healthは起動検証済み状態とDBの世代だけを確認し、全所持品を走査しない。操作中に定義不一致を検出した場合は保存を中止し、processの検証状態を不可逆に失敗へ変更してhealth 503を返す。修復後の再稼働には再起動・再検証が必要となる。外部SQLで改変された未アクセス行をhealthで即時検出する保証はない。

## 実行済み検証

Windows / .NET 10 / Testcontainers PostgreSQL 16 Alpine。Release構成。

| コマンド | 結果 |
|---|---|
| `dotnet build backend/gateway/GatewayServer.slnx -c Release` | 成功、警告・エラーなし（incremental build） |
| `dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj -c Release` | 65 / 65 成功（50秒） |
| ProgressItemCatalog filter（上記の後に重複property試験5件を追加） | 17 / 17 成功 |
| 統合作業用ブランチでのProgress全試験（上記5件を含む） | 70 / 70 成功（57秒） |
| `dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --filter FullyQualifiedName~ItemCatalogFingerprint` | 29 / 29 成功 |
| Gateway Inventory / ItemCatalog / Gather / Trade 関連filter（fingerprint追加前） | 50 / 50 成功 |
| `Start-TradeProof.ps1 -SmokeTest`（別ポートの破棄可能DB） | Progress / Auth / Gateway 2台の起動・ポート待機成功、終了時に回収。クライアント操作は対象外 |

実DB試験には、強制COMMIT前失敗時の資産・採集期限・図鑑のrollback、再送、業務拒否後の次操作、期限切れepoch、新セッション/後継processのfence、有限queue、満杯所持品での装備交換、取引と通常操作の同番号競合、討伐報酬と通常操作の資産共有を含む。カタログ違反、採集の同時再送、healthの非全走査と不可逆停止、報酬writerが破損資産を書き戻さないことも確認した。

この検証は3万人同時接続・Zone上限・本番RPO/RTOの測定ではない。Gateway関連のbuildでは既存 `LaunchArgs.cs` のnullable警告が1件出る。リモートCIは未実行。
