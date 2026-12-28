# 配備台帳・専用fixtureの独立レビュー

2026年10月11日。判定: **approve（local診断設計・採用台帳の記載整合のみ）**。

担当は実装・棚卸し担当と別の`w0_review` subagent、GPT-6.1 Sol / medium。レビュー対象は採用台帳、fixture仕様、README、0.2.0-candidateのmanifest。読取りのみで確認し、コード/サービス/DB変更・build/test・外部送信は行わなかった。最終記録では数値・算式・対象・gateを変更せず、version/state/design_reviewを設計固定metadataへ移した。

| 指摘 | 修正と再確認 |
|---|---|
| 校正noise30秒と評価120秒の窓不一致 | 全runを30秒warmup/120秒観測/30秒drainへ統一。反復と予算も66runs/270分、20runs/90分へ整合 |
| 外部host負荷の混入 | 非fixture CPUとquiet-window、pair差、memory条件、帰属不能invalidを固定。既存runtime/Editorを無断停止しない |
| bootstrap統計量・回帰判定不明 | paired相対差の算術平均、分位とBonferroni family、受付率損失の上限を明示 |
| runner4KiB上限とadmin64KiB payloadの不整合 | normal/social/owner laneとadmin snapshot laneを分離し、68KiB/requestとadmin総256KiB、全体concurrencyへの算入を明示 |
| overheadのJSON oracle欠落 | 3pair各CPU/RSS/primaryの相対増加5%上限、零off基準/欠測invalidを固定 |
| A/A noiseの負荷trace未指定 | quiet/burst4level校正→lowest選択→選択burst unchanged A/A→同trace overhead→評価凍結へ順序固定。noise無効後のlevel変更禁止 |

最終報告: 文書とmanifestの数値・負荷・反復数・算式・gateは整合、追加の必須修正なし。台帳の観測証跡はlocal role/listener/5metrics/2container/schema存在を支えるが、current source・配布binary・実ロードの一致、live機能利用、Housing採用、全hostを支えない。

`design_frozen_only`の範囲は専用診断設計のみ。fixture実行・基準線・性能改善・障害復旧・runtimeはnot_run、実行gateとW0全体/利用先受理はpending。source-binding-unknownとunknown-adoptionを保持する。親担当の最終参照・保護hash・JSON整合検査は[verification.json](../../outputs/service-separation-w0-preflight-20261011/verification.json)へ記録する。
