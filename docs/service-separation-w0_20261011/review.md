# W0 共通契約案の独立レビュー記録

2026年10月11日。判定: **approve（README・05・06・08の設計案文書のみ）**。

レビュー担当は実装・棚卸し担当と別のCodex subagent `w0_review`（GPT-6.1 Sol / medium）。要求、承認済み計画、現行ソース、3契約案と索引を読み取りで確認した。モデル/effortはspawnで指定し、実行速度/tierを変更したとは主張しない。Claudeへ送信・照会していない。レビューの対象は本フォルダの4文書で、本記録と検査スクリプト/JSONは親担当が最後に検査する。

| 指摘 | 対応 | 再確認 |
|---|---|---|
| 入口未到達の通信失敗を受付率分母から隠せる | offered_attempts/arrival/acceptedを分離。入口とE2E両率、未到達/未確認/unknown、観測窓照合、probe開始境界を明記 | 修正確認・解消 |
| READMEと05/06本文の契約ID/版不一致 | SEP-05-W0-FAILURE/0.1-draft、SEP-06-AUTHZ-W0/0.1.0-draftへ索引を統一 | 修正確認・解消 |
| Progress故障fixtureが未受付を一律Busyとしていた | queue/dispatcher既知未受付=Busy、HTTP/保存不可=Unavailable又は明示拒否、commit不明=unknownへ限定。callerが未commitを証明できなければ保守的unknown | 修正確認・解消 |

最終レビュー報告: 追加の必須修正なし。承認済み計画の不変、現行ソース根拠、順序・冪等・fencing、有限資源、未採用機能のgate除外は整合。全機能未網羅、採用設定未確認、未実証の記載を確認。

このapproveは設計候補の記述整合性の評価である。各契約案の製品方針採用、未決値の決定、対象経路の引渡し受理、AC、基準線、性能、実DB/Redis/Gateway/Zone/Clientは承認しない。runtime・AC判定はnot_run、利用先引渡し受理はpending。

親担当の最終検査は[verification.json](../../outputs/service-separation-w0-20261011/verification.json)に保存する。コードや承認本文が後から変わった場合はsource hashの差異を再確認し、このレビューを新しい差分へ自動継承しない。
