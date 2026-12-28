# docs/ 索引

`docs/` には 190 件を超える文書がある。ここには、現在の入口になる文書だけを分類して挙げる。
最終確認: 2026-12-04（develop 6876b29f）。「仕様」「設計」「運用・検証」の日付なし文書は同日にコードと照合して更新した。日付つきの文書は当時の記録なので更新していない。リンクはすべて `docs/` からの相対パス。

## 入口・現状

- [README.md](../README.md) — リポジトリの構成。本番は C++ サーバー（`server-cpp/`）、`backend/` の C# は参照実装・E2E・移行ツール
- [system-gap-analysis.md](system-gap-analysis.md) — システム不足・課題一覧。§13 に 2026-12-04 時点の対応表（§10〜12 は過去の状況）

## 計画（進行中）

- [home-hosting-h3-azure-relay-plan_20261029.md](home-hosting-h3-azure-relay-plan_20261029.md) — 自宅ホスティング H3（Azure リレー）。§11〜12 に最新のリハーサル結果
- [home-hosting-h1-h3-migration-plan_20261011.md](home-hosting-h1-h3-migration-plan_20261011.md) — 自宅ホスティングの移行計画（H1〜H3）
- [control-panel-remote-stack-plan_20260917.md](control-panel-remote-stack-plan_20260917.md) — 制御パネルの k3s 混在構成への追随計画
- [adventure-remote-integration-plan_20260915.md](adventure-remote-integration-plan_20260915.md) — 冒険（Adventure）の remote 統合計画
- [gantt-on-device-verification-procedure_20260916.md](gantt-on-device-verification-procedure_20260916.md) — 実機検証の手順（ユーザーが実施）
- [stage5f-transfer-skill-handoff-plan_20260912.md](stage5f-transfer-skill-handoff-plan_20260912.md) — Stage5F（ゾーン転送とスキル）の引継ぎ計画

## 設計

- [seamless-gateway-design.md](seamless-gateway-design.md) — Gateway とゾーンの全体設計（C++ 現行実装との対応つき）
- [server_transition_flow.md](server_transition_flow.md) — ゾーン転送の流れ（Protocol 2: prepare/drain/switch/activate/retire）
- [zone-transfer-handoff-coordinates_20261117.md](zone-transfer-handoff-coordinates_20261117.md) — 転送時の座標・速度の引継ぎ
- [client-ui-frost-design_20261119.md](client-ui-frost-design_20261119.md) — クライアント UI（Frost）の設計

## 完了した撤去計画（記録）

- [gateway-legacy-removal-plan_20261116.md](gateway-legacy-removal-plan_20261116.md) — Gateway 旧経路の撤去（`35c9aa55`）
- [remove-dungeon-housing-plan_20261117.md](remove-dungeon-housing-plan_20261117.md) — ダンジョン・ハウジングの撤去（`ee5d1f44`）

## 仕様

- [progress-persistence-spec.md](progress-persistence-spec.md) — 進行データの永続化
- [status-system-spec.md](status-system-spec.md) — ステータス
- [quest-system-spec.md](quest-system-spec.md) — クエスト
- [quest-journal-spec.md](quest-journal-spec.md) — クエスト日誌
- [item-inventory-system-spec.md](item-inventory-system-spec.md) — アイテムとインベントリ
- [skill-system-spec.md](skill-system-spec.md) — スキル
- [guild-system-spec.md](guild-system-spec.md) — ギルド
- [party-system-spec.md](party-system-spec.md) — パーティ
- [chat-system-spec.md](chat-system-spec.md) — チャット
- [enemy-system-spec.md](enemy-system-spec.md) — 敵とクリーチャー
- [menu-system-spec.md](menu-system-spec.md) — メニュー
- [title-login-screen-spec.md](title-login-screen-spec.md) — タイトルとログイン画面
- [toon-shader-spec.md](toon-shader-spec.md) — トゥーンシェーダー
- [toon-phase2-spec.md](toon-phase2-spec.md) — トゥーン環境・Terrain
- [enemy-behavior-authoring.md](enemy-behavior-authoring.md) — 敵の行動グラフの作り方（Unity 編集と C++ 実行）
- [gameplay-particles.md](gameplay-particles.md) — ゲームプレイのパーティクル
- [build-automation-spec.md](build-automation-spec.md) — ビルド自動化

## 運用・検証

- [CPP-CUTOVER-PROD.md](../deploy/CPP-CUTOVER-PROD.md) — C++ 本番の切替・復帰手順
- [operations-runbook.md](operations-runbook.md) — 運用手順（起動前チェック、バックアップと復旧）
- [pi-remote-migration-runbook_20260916.md](pi-remote-migration-runbook_20260916.md) — Pi への移行手順
- [control-panel-redesign_20260922.md](control-panel-redesign_20260922.md) — 制御パネルの再設計
- [adventure-v2-e2e_20260922.md](adventure-v2-e2e_20260922.md) — 冒険 v2 の E2E 検証
- [README.md](../deploy/README.md) — デプロイ構成（C++ 本番の k3s・i3、C# 比較用資材の位置付け）
- [adventure-slice-vs00-e2e-harness.md](adventure-slice-vs00-e2e-harness.md) — 冒険 E2E ハーネス（旧 VS00 入口は撤去済み、現行は V2）

## 履歴

完了済みの段階文書（`adventure-slice-*`、日付つきの `control-panel-*` 検証記録、`*-handoff_*` の旧版など）は、この索引には載せない。`docs/` 直下で日付つきの名前を探すと見つかる。
