# 13 制作した景観とゲームの接続

作成日: 2026-09-28（Asia/Tokyo）  
状態: 計画初版。機能実装・実機検証・運用変更は未実施。  
優先度: 最優先  
[全体索引](README.md) / [実行順序・共通受入](00-roadmap.md)

## 1. 現状と根拠

制作用の街・草原、表示用採集Prefabが存在。表示確認と実ゾーン・採集ノード・Colliderへの接続は別工程で、現在の登録状態を実装開始時に再確認する。

- [unity/Assets/_Shared/Resources/Admin/WorldScenes.asset](../../unity/Assets/_Shared/Resources/Admin/WorldScenes.asset)
- [unity/ProjectSettings/EditorBuildSettings.asset](../../unity/ProjectSettings/EditorBuildSettings.asset)
- [unity/Assets/_Client/Art/GatheringProps/README.md](../../unity/Assets/_Client/Art/GatheringProps/README.md)
- [unity/Assets/_Client/Scenes/StarterMeadowA/README.md](../../unity/Assets/_Client/Scenes/StarterMeadowA/README.md)

コードは2026-09-28の作業ツリー、検証実績は参照文書の記録に基づく。未確認の機能は未実装と断定しない。過去の成功を現行差分の成功として扱わず、着手時に再確認する。

## 2. 目的と対象範囲

制作した街と草原を、実サーバーから往復でき、採集・戦闘・生活が行える場所にする。

StarterTownBとStarterMeadowAを候補として、各1地域を既存ゾーンへ安全に接続。無関係なシーン、outputs、unity_clone群を移動・削除しない。

## 3. 依存関係と変更候補

前提: なし。計測・設計から単独着手可能。

依存先は全文書の完了待ちではなく、[ロードマップの引渡し条件](00-roadmap.md#依存関係の引渡し条件)を満たす最小成果物を受け取る。変更候補は上記のコード・設定・データと、それに対応するテスト／運用文書。既存文書は背景資料であり、古い未実装記述をそのまま採用しない。新API・DB表・アセットの正式名称は設計レビューで確定する。

## 4. 実施段階と成果物

1. **設計・基準線** — シーン、TerrainData、Collider、WorldScenes、Addressables、Client／Serverビルド登録を対応表にし、専用コピーと復元点を確保する。
2. **最小実装** — 境界、ローカル座標、スポーン、復帰地点、NPC・採集ノードIDを接続。表示用アセットへ用途別Colliderを追加し、サーバーへ装飾を不要に持ち込まない。
3. **統合・評価** — 街→草原→街、室内出入り、死亡復帰、採集再出現を実Clientで確認し、昼夜相当の照明と負荷も比較する。

成果物: 設計上の決定記録、対象差分と設定、以下の条件に対応する検証証跡、既存状態へ戻す手順。数値は明示の承認がない限り初期提案値であり、予算や納期の確約ではない。

## 5. 受け入れ条件

- [ ] AC-13-1: 実Clientが両ゾーンを往復し、権威、進行、装備が保持される。
- [ ] AC-13-2: 街路・入口・室内・採集地点の指定経路で、床抜け・埋没・通行不能・遠隔採集が0件。
- [ ] AC-13-3: シーン差分と前後画像、配置ID一覧、元へ戻す手順を残し、既存シーンの機能を維持する。
- [ ] 共通: 要件・差分・回帰・安全性・保守性のレビューを完了し、未実施検証を明記する。

## 6. 検証方法

Unity Editorの階層・地形・Collider検査、Client/Serverビルド、実Zoneで複数回往復。TerrainとTerrainColliderのデータ一致、建物入口の移動再現を含める。

証跡は `outputs/aaa-mmorpg/13/<run-id>` に保存する計画とする。今回この出力先は作成しない。ソース／ビルド版、構成、実行日時、入力条件、期待値・実測値、合否、未実施理由をREADMEと機械可読結果に残す。fixture、Editor、実Player、実DB、本番相当環境の結果は区別する。

## 7. リスクと復元

共有TerrainDataや配置元の変更は別シーンへ波及する。専用データと追加型登録で隔離し、旧ゾーンへの接続先を残す。

この計画書の作成だけではゲーム・データ・公開環境を変更しない。実装時は対象の既存差分を保持し、公開操作は実行前にユーザー確認を得る。

## 8. 決定が必要な事項

正式採用する街・草原、既存Village/Grasslandとの置換関係、初期配置、家の利用範囲。

未決定でも現状調査、依存契約の整理、検証設計は進められる。選択で作品方針・互換性・費用が大きく変わる段階は、比較可能な案と試作結果を揃えて判断する。

