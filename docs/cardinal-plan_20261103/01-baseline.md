# 基準線と能力台帳

2026年11月3日 JSTの読み取り調査。ソースの存在、資料上の限定受入、現在の稼働を区別する。稼働サービス・実DB・利用枠へのプローブは今回行わない。参照版はsource-manifest.jsonに記録する。

## 現行の接続点

| 領域 | 所有ソースや資料 | 確認範囲と不足 |
|---|---|---|
| ゲーム構成 | [README](../../README.md) | Unity権威サーバーと.NETバックエンド。30,000人収容を示す実測は取得していない |
| クエストと資産 | [QuestCatalog](../../backend/gateway/GatewayServer/QuestCatalog.cs)、[Progress起動](../../backend/gateway/ProgressServer/Program.cs) | カタログ読込と起動検証が存在。動的な全consumer同時有効化の実証とは別 |
| 監査検索 | [AuditQueryApi](../../backend/AuditLog/AuditLog.Server/AuditQueryApi.cs)、[Reader](../../backend/AuditLog/AuditLog.Server/PostgresAuditReader.cs) | events/export/detail、Bearer検証、検索監査、有限同時数4、API期限5秒、SELECT専用DB境界。bounded_live_pageで全証拠を保証しない |
| 監査統合 | [実装状態](../player-audit/implementation-status.md) | 冒頭でStage6B完了・Stage6F残存。専用worktreeの限定成功をこのcheckoutの稼働成功に転用しない |
| パネル | [README](../../tools/control-panel/README.md) | 個別操作と診断が存在。記載段階ではClientとUnity Zoneのproducerが未接続、監査DB検索接続も未対応 |
| 管理分離 | [SEP-01](../service-separation-plans_20261011/01-admin-execution.md) | 有限worker、保存版、単一writer、期待版CASの計画 |
| 分析と処分 | [SEP-19](../service-separation-plans_20261011/19-analytics-audit-sanctions.md) | 分析、耐久証拠、検出、案件、処分を分離する計画 |
| 有効化と配送 | [SEP-21](../service-separation-plans_20261011/21-catalog-activation.md)、[SEP-23](../service-separation-plans_20261011/23-content-delivery.md) | manifest・適用版・許可Client版・停止状態はSEP-21が正本。SEP-23は配送担当。計画の存在を実装済みとしない |
| Muse能力 | [capability_catalog.py](P:/Languages/Python/muse-factory/outputs/ai-factory/factory/capability_catalog.py) | 閉じた能力カタログ。登録は実行許可を与えずserver_mutations等がunavailable。新しいレビュー済み専用能力が必要 |
| Museキュー | [queue](P:/Languages/Python/muse-factory/outputs/ai-factory/factory/assessment_queue.py)、[readiness](P:/Languages/Python/muse-factory/outputs/ai-factory/factory/assessment_readiness.py) | OSロック、pause監視、uncertain分類、保存状態診断が存在。診断はpreflight・生存・実行許可ではない |
| Muse受入 | [WORK CONTEXT](P:/Languages/Python/muse-factory/docs/WORK-CONTEXT.md)、[AGENTS](P:/Languages/Python/muse-factory/AGENTS.md) | 全体未完、結果不明の既存案件と正式gate不足を記録。再送・停止解除・旧phase再利用をしない |

既存dirty変更はbaseline-git-status.txtに保持する。ゲームソースやMuse常駐ソースへ書き込まず、この計画ディレクトリだけを今回の所有変更にする。

## 段階0の能力台帳

台帳には能力ID、所有者、実ソース／build hash、経路、必要権限、OS、最大入力、期限、CPU／RAM／VRAM／disk／帯域、費用上限、残枠、停止・復旧、試験証拠、確認日時を持たせる。状態はsource_present、verified_in_isolation、verified_integrated、unknown、unavailable。未確認を利用不可と混同しない。

| 能力 | 初期状態 | 受理までに必要な確認 |
|---|---|---|
| 監査検索をMuseから参照 | source_present | 対応build、閲覧資格、到達性、検索監査、欠測・ページ境界、保持 |
| 地域集計と履歴 | unknown | producer対象、連番・watermark、欠測辞書、履歴保存、有限資源 |
| 大規模モデル統括 | unknown | 実モデル版・利用面・契約枠・残枠・データ条件・期限・観測方法 |
| 小型モデル地域分析 | unknown | 同一入力評価、構造化出力、資源分離、期限超過時の保留 |
| Muse専用ゲーム操作 | unavailable | 現行catalogはserver_mutationsを利用不可としている。新能力、認可、対象版、停止、監査の受入 |
| クエストと設定候補 | source_present | 既存catalogを入力に候補を作り、schemaと意味を検証する経路 |
| 会話とNPCと配置と地形 | unknown | 到達・戦闘・進行検査、world定義の所有者、隔離Unity検証 |
| 3Dと音と演出 | unknown | 実ツール、利用条件、生成からimport・buildまでの実証。TTSでゲーム素材全般を対応済みとしない |
| コードとDB更新復旧 | unknown | Muse標準releaseへの接続、DB復元訓練、互換表、結果不明時の保留 |
| 端末検知 | unknown | 製品比較、対象OS、収集情報、障害影響、利用条件の採否 |
| 30,000人の観測処理 | unknown | 合成観測負荷と実Unity Zone収容の別試験 |

既存機材の台数やGPU余力を記憶から確定しない。読み取りinventoryで搭載量・稼働予約・空き資源を確認し、ゲーム保護枠を先に予約する。足りなければ生成頻度・並列数を下げ、必須試験を省いて合格にしない。

## 既存計画との引渡し

| 所有計画 | 受け取る最小成果物 |
|---|---|
| SEP-01 | 有限worker要求・完了契約、保存版とwriterの確定規則 |
| SEP-05／06／07／08 | 障害時継続表、認可表、互換表、同条件の性能基準線 |
| SEP-19 | event辞書、耐久証拠・保持・削除、規則と案件・処分の正本契約 |
| [SEP-11](../service-separation-plans_20261011/11-account-deletion-revocation.md) | 第1段階の削除状態機械・handler契約・共通ベクタ、tombstone耐久保存と復元gate、受理位置／保存先復元位置、対象台帳。実削除統合前に第2段階の全実handler登録・保持例外・完了報告・全保存先復元gate |
| SEP-20／21 | 耐久scheduleとreceipt、scope分類、単調fence、consumer台帳、停止ACKとlease |
| SEP-23 | 同一manifestの配送とClient検証、部分配布・破損・旧版の扱い |
| Muse | 正式受付とpreflight、共有lock、能力認可、独立レビューと標準release、停止・保留の所有権 |

引渡しに契約ID／版、対象経路、未実証項目、受理者、証拠を付ける。上流改版で影響する経路だけ統合を保留する。SEP-21の分類cache障害時の通常報酬閉鎖、pending期限と中止、閉鎖許容時間は既存の未決事項として採用判断へ戻す。

SEP-11第1段階は削除ベクタ検証の前に受理し、本体の観測・分析の最小実証は止めない。合成fixtureを実退会統合合格とせず、実接続後に同じケースを再実行する。
