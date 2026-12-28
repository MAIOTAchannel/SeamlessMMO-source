# gate 2 昇格時の v2 経路 実機検証チェックリスト

作成日: 2026-09-15
状態: gate 2 が develop で有効になった時点で実施する。

## 前提

- protocol gate 2 は develop ブランチで現在無効。
- Unity client の v2 経路は EditMode fixture でのみ検証済み（`adventure-remote-integration-plan_20260915.md` B5）。

## gate 2 昇格時の必須確認項目

| # | 項目 | 確認方法 |
|---|------|----------|
| G2-01 | v2 セッション確立 | Unity Editor + remote Gateway で `SessionAcceptedPacket` を受信し、`ProtocolVersion == 2` であること |
| G2-02 | `CatalogItemCount` / `CatalogQuestCount` | remote の full snapshot が配る shop 全件（18 件）と quest 全件（5 件 / 10 目的）が Client の定数と一致すること |
| G2-03 | 表示カタログ | Client の表示カタログが shop 全件から生成されること（固定件数ではなく catalog 定数による） |
| G2-04 | `AdventureClientCommandMapper` の operation 宣言 | Client 側の operation 宣言が Gateway の `AdventureRemoteCommandMapper.IsRemoteAdventureOperation` と一致すること |
| G2-05 | adventure 操作 end-to-end | Unity Editor から remote Gateway 経由で permit → gather → craft → equip → quest report を実行し、結果パケットが Client に到達すること |
| G2-06 | command metadata | `AdventureInteractionRequestPacket` に `ProtocolVersion` / `CommandEpoch` / `Sequence` / `ExpectedProgressRevision` が正しく載ること |
| G2-07 | E2E テスト有効化 | `AdventureTrailRemoteE2ETests` の `Skip` を外し、`dotnet test --filter AdventureTrailRemoteE2ETests` が全パスすること |

## 関連ファイル

- `AdventureClientCommandMapper`: Unity client 側の operation 宣言
- `AdventureRemoteCommandMapper`: Gateway 側の operation 写像
- `ClientProgressCommandState`: v2 command metadata 管理
- `AdventureOperationClientState`: permit / operation sequence 管理
