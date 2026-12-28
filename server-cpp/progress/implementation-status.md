| メソッド | パス | 担当 | 状態 |
|---|---|---|---|
| GET | /health | main | Canonical V6 比較一致 |
| POST | /api/progress/session | trade | 実装済み・比較一致。Canonical の入力・認証と43表、IsolatedProof の登録・再送・失効と26表を照合。共通 DTO・ASP.NET 応答へ移行し、重複・数値表記と日本語・絵文字を比較一致 |
| POST | /api/progress/command | trade | 実装済み・比較一致。決済と台帳、並行再送、取り消しの両順序、ロールバック、C# ↔ C++ 双方向の引継ぎを各43表で照合。共通 DTO・ASP.NET 応答へ移行し、重複・数値表記と日本語・絵文字を比較一致 |
| POST | /api/progress/rewards/kill | normal | Canonical の新規拒否・保存済み再送が比較一致。IsolatedProof の新規報酬、8並行初回付与、他ユーザーの競合、満杯時の経験値のみの付与、ロールバック・型破損と26表が一致 |
| POST | /api/progress/normal/session | normal | 新規・再登録、既存セッションの復元、所有者交代、日本語と絵文字を含む応答が比較一致 |
| POST | /api/progress/events | normal | Canonical で撃破・訪問、5並行再送、他ユーザーとの EventId 競合が比較一致 |
| POST | /api/progress/normal/query | normal | スナップショット・古い所有者・並行読み取り、列型の破損・修復・再起動が比較一致 |
| POST | /api/progress/normal/command | normal | 購入の4並行再送、採集結果・outbox の挿入失敗時のロールバック、満杯時の装備交換、C#↔C++ の相互運用が比較一致 |
| POST | /api/progress/normal/recorded-command | normal | 保存結果の有無、ハッシュ競合、旧所有者のコミットを待つ照会、日本語と絵文字を含む保存結果が比較一致 |
| POST | /api/progress/normal/recovered-gather | normal | Canonical で保存済み Gather、配置不一致、並行照会が比較一致 |
| POST | /api/progress/invalidations/read | normal | Canonical で700件の未配送行・並行読み取り・cutover 中の拒否を比較一致 |
| POST | /api/progress/invalidations/ack | normal | Canonical で256件境界、期限切れ削除、再送、fencing、C++→C#→C++ の相互運用と43表を比較一致 |
| POST | /api/progress/lifecycle-recovery/claims/create | lifecycle_recovery | 実装済み。consumer の比較交換・冪等再送・通常コマンドとの競合を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/current-consumer | lifecycle_recovery | 実装済み。登録と claim 作成の順序、ロック中の gate 再検査を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/checkpoint | lifecycle_recovery | 実装済み。世代更新、再送、失効した event leaseを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/takeover | lifecycle_recovery | 実装済み。古い fence、同じ所有者の再送、retirement 相関の変更拒否を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover | lifecycle_recovery | 実装済み。再送、version 上限、両方向のプロセス切替を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/complete | lifecycle_recovery | 実装済み。確定、再送、両方向のプロセス切替を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/completions/query | lifecycle_recovery | 実装済み。履歴、型破損、DTO の重複キーと数値表記を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/inspect | lifecycle_recovery | 実装済み。close・switch・cancel の分類と結果行の欠落を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/advance-close | lifecycle_recovery | 実装済み。確定、再送、最終シーケンスの上限を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/advance-switch | lifecycle_recovery | 実装済み。両 placement の原子更新、履歴の再送、receipt 欠落を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/prepared-cancel | lifecycle_recovery | 実装済み。never-opened の確定、再送、gate 変更時の rollbackを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-events/lease | lifecycle_recovery | 実装済み。元の transfer との突合、再起動後の lease 再発行を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-events/submit | lifecycle_recovery | 実装済み。報酬の一度限りの適用、ユーザー間競合、gate 変更時の rollbackを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-gather/lease | lifecycle_recovery | 実装済み。transport の差し替え、再起動後の lease 再発行を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-gather/query | lifecycle_recovery | 実装済み。保存済み・未記録の照会、hash 不一致、旧通常コマンドとの競合を含む要求列で応答・全43表一致 |
| POST | /api/progress/placements/prepare | placements | Canonical V6 で応答・43表が比較一致。並行再送とユーザー間のロック分離を確認 |
| POST | /api/progress/placements/activate | placements | Canonical V6 で応答・43表が比較一致。単一 Active と並行再送を確認 |
| POST | /api/progress/placements/close | placements | Canonical V6 で応答・43表が比較一致。適用済みイベントの最終シーケンスと並行再送を確認 |
| POST | /api/progress/placements/switch | placements | Canonical V6 で応答・43表が比較一致。記録の一意性と古い fencing token の拒否、C#→C++→C# の相互運用を確認 |
| POST | /api/progress/placements/prepared/cancel | placements | Canonical V6 で応答・43表が比較一致。Prepared の取消と再送を確認 |
| POST | /api/progress/placements/orphan/close | placements | Canonical V6 で応答・43表が比較一致。期限と適用済みイベントによる拒否、再送を確認 |
| GET | /health/guild | main | Canonical V6 比較一致 |
| POST | /api/guild/create | guild_friends | Canonical V6 で応答・43表が比較一致。生成 ID を対応付け、日本語・絵文字を含む作成、再送、保存結果の破損を確認 |
| POST | /api/guild/accept-invite | guild_friends | Canonical V6 で応答・43表が比較一致。同一ユーザーの並行再送、同一ギルドへの複数ユーザーの参加、古い fencing token を確認 |
| POST | /api/guild/leave | guild_friends | Canonical V6 で応答・43表が比較一致。マスターの交代、最後のメンバーの脱退、再送、除名との競合の両順序を確認 |
| POST | /api/guild/kick | guild_friends | Canonical V6 で応答・43表が比較一致。権限、除名、対象不在、再送と脱退との競合の両順序を確認 |
| POST | /api/guild/recorded-command | guild_friends | Canonical V6 で応答・43表が比較一致。結果の取得、入力の競合、null の名前を含む未記録、破損結果、世代変更を確認 |
| POST | /api/guild/own-snapshot | guild_friends | Canonical V6 で応答・43表が比較一致。自ギルドの取得、解散後の所属なし、古い fencing token を確認 |
| POST | /api/friends/command | guild_friends | Canonical V6 で応答・43表が比較一致。操作順序、受信とフレンドの上限、並行する相互申請の両順序、最後の1枠と結果の一意性を確認 |
| POST | /api/friends/read | guild_friends | Canonical V6 で応答・43表が比較一致。フレンド一覧、認証、古い fencing token を確認 |
| POST | /api/guild/invite-eligibility | guild_friends | Canonical V6 で応答・43表が比較一致。招待の可否、対象の状態、古い fencing token を確認 |
