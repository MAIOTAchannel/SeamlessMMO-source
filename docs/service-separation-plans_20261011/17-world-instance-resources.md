# SEP-17 常設世界と一時インスタンスの実行資源

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P1**。依存段階: **W2**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

常設Zone、一時Dungeon、Housing、イベント会場の寿命と実行予算を分ける。allocationとsimulationの権威を混同しない。

## 1 現状と対象

**P1・具体化不足。** ダンジョン、住宅、blue/green、Agonesの計画を活かし、常設世界、一時Dungeon、Housing、イベント会場の容量予算と寿命を分ける。割当設計自体は検討済みなので新機能として数えない。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [Dungeon予約](P:/UnityProjects/SeamlessMMO/docs/dungeon-system-design_20260909.md:169)、[H1のFleet配置](P:/UnityProjects/SeamlessMMO/docs/home-hosting-h1-h3-migration-plan_20261011.md:98)。 [Dungeonの満員待機に関する既存未決事項](P:/UnityProjects/SeamlessMMO/docs/dungeon-system-design_20260909.md:24)。募集ticket、ログイン待機券、instance満員待機は別の対象単位として採否を決める。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-05 機能停止時のゲーム継続範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/05-failure-behavior.md) | 版付き障害時挙動表、正本一覧、実装入口の対応、障害fixture仕様。 対象は現行機能と採用済み機能。未採用機能の追加は後続採用時の改版として扱う。 W0受理は現行/採用済み機能の対象経路だけとし、未採用SEP-21や未登録の削除ハンドラの行完成を待たない。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-08 分離を決める計測と障害範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/08-measurement-and-boundaries.md) | 第1段階: 計測辞書、基準線fixtureとばらつき、実証前に設計担当が固定しレビュー担当が受理した相対許容・有限資源・不変条件。第2段階: ユーザーが決定した正式SLOと再判定対象。P0の最小実証は第1段階で進める。 ACごとの評価kind、干渉成立の対照trace、改善指標の方向・正の最小幅・信頼下限と回帰上限。 |

条件付き前提:

- [SEP-09 永続所属とオンライン情報の所有者](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/09-social-ownership.md) (trigger_id=instance_membership_eligibility): Party/Guild membershipをinstance資格・再入場判断へ追加する工程だけ現在権限revision契約を受け取る。

関連する既存計画:

- [AAA-05既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/05-endgame.md)
- [AAA-20既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/20-load-capacity.md)
- [AAA-23既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/23-backup-recovery.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

予約ID、用途、容量、起動世代、warm pool、lease、再入場、drain、空instanceと孤児予約の回収を定める。 参加中・回復中の判定源は既存Dungeonの予約ID/zone incarnationと現在placement/admissionの正本とし、Party一覧だけから空instanceと判定しない。将来membershipを資格に使う範囲だけSEP-09を追加で受け取る。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 常設Zoneを維持した専用構成で、一用途の一時instanceを予約→起動→参加→退出→回収まで通す。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 同時作成、起動失敗、party解散、接続断、再入場、drain、allocator停止、孤児予約を確認する。 競合burstあり/なしで変更前の干渉を確認し、変更後の同一burstありtraceで事前固定した正の改善幅を判定する。変更なしの対照が同じ値を返すケースを暫定合格としない。 現行のinstance規模が小さくても、同じ隔離fixtureの用途別予算なし診断runを対照として干渉の実在を確認し、同じ集中traceの予算ありrunで正の改善を要求する。対照の診断差分を明示し、本番の予算を解除しない。 予算あり/なしの診断runは同じbuild・instance起動/予約/配置/回収・workerのコード経路を通し、差分を予算設定だけに限定する。予算なし専用のmock・別scheduler・別allocatorへ置換せず、設定差分と主要call path/traceで同じ経路であることを確認する。 同一経路の合否基準は試験前にspan辞書・対応付け規則・除外対象を固定する。両runで同じ起動/予約/配置/回収/worker要求IDを対応付け、予算チェック・予算待機・拒否そのもののspanだけを除いた正規化call span種別と親子のcall edge集合が一致することを必須とする。予算拒否で後続に進めない要求は同一受付/予算判定点までの経路を比較し、別途両runで受付成功する共通probeで後続全経路の一致を確認する。出現回数と待機時間は一致を要求せず性能差として測る。未対応要求/欠測、固定した除外外のspan/edge差分、専用mock/別実装への迂回があれば同一経路は不合格とし、隔離の暫定合格にも数えない。 共通probeの選択基準・要求一覧/入力・起動/予約/配置/回収/worker各経路のカバレッジ・両runで受付成功する条件も試験前に固定する。結果を見て成功した要求だけをprobeへ選び直さず、予定probeが拒否/欠測なら同一経路証明は不成立として再設計・改版後に試験をやり直す。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **用途別資源予算、allocation/lease/drain/回収状態機械、最小対向経路。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-17-1: 一時instanceの集中で常設ZoneのCPU/入場枠SLOを破らず、用途別資源予算を守る。 性能はSEP-08第1段階の変更前同一混合負荷基準線と事前固定した相対許容で暫定判定し、正式SLO未決時に正式合格とせず、確定後に再判定する。 評価kindはisolation_improvement。変更前に干渉がばらつきを超えて実在し、変更後に事前固定した方向の改善量の信頼下限が正の最小改善幅を超えることを要求する。同等/ノイズ内または干渉なしでは暫定合格にしない。他の重要指標の回帰上限も守る。
- [ ] AC-SEP-17-2: 予約と起動世代を照合し、旧instanceへ参加させず、同じ予約の二重起動を拒否する。
- [ ] AC-SEP-17-3: 空instanceと孤児予約を期限内に回収し、参加中・回復中のplayerを誤って破棄しない。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

同時作成、起動失敗、party解散、接続断、再入場、drain、allocator停止、孤児予約を確認する。 競合burstあり/なしで変更前の干渉を確認し、変更後の同一burstありtraceで事前固定した正の改善幅を判定する。変更なしの対照が同じ値を返すケースを暫定合格としない。 現行のinstance規模が小さくても、同じ隔離fixtureの用途別予算なし診断runを対照として干渉の実在を確認し、同じ集中traceの予算ありrunで正の改善を要求する。対照の診断差分を明示し、本番の予算を解除しない。 予算あり/なしの診断runは同じbuild・instance起動/予約/配置/回収・workerのコード経路を通し、差分を予算設定だけに限定する。予算なし専用のmock・別scheduler・別allocatorへ置換せず、設定差分と主要call path/traceで同じ経路であることを確認する。 同一経路の合否基準は試験前にspan辞書・対応付け規則・除外対象を固定する。両runで同じ起動/予約/配置/回収/worker要求IDを対応付け、予算チェック・予算待機・拒否そのもののspanだけを除いた正規化call span種別と親子のcall edge集合が一致することを必須とする。予算拒否で後続に進めない要求は同一受付/予算判定点までの経路を比較し、別途両runで受付成功する共通probeで後続全経路の一致を確認する。出現回数と待機時間は一致を要求せず性能差として測る。未対応要求/欠測、固定した除外外のspan/edge差分、専用mock/別実装への迂回があれば同一経路は不合格とし、隔離の暫定合格にも数えない。 共通probeの選択基準・要求一覧/入力・起動/予約/配置/回収/worker各経路のカバレッジ・両runで受付成功する条件も試験前に固定する。結果を見て成功した要求だけをprobeへ選び直さず、予定probeが拒否/欠測なら同一経路証明は不成立として再設計・改版後に試験をやり直す。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-17/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

台数縮小だけでZoneを破棄しない。現在参加とdurable状態を照合し、常設世界のsource retirementを既存契約に従わせる。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

各用途の台数/CPU/メモリ、warm数、再入場期限、Agones採否と配備環境。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
