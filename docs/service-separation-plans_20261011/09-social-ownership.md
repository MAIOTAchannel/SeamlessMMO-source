# SEP-09 永続所属とオンライン情報の所有者

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P1**。依存段階: **W2**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

永続Guild/Friend、一時Party、presence、接続route、Zoneのvitalsの正本を区別する。既存Redis共有とremote Guild APIを再利用する。

## 1 現状と対象

**P1・具体化不足。** Party、Guild、Friend、presenceは既に存在する。分離候補を検討する際、Guildの永続所属・権限、Partyの一時的編成、presenceの有効期限、接続ルート、ZoneのHP/MPを別の正本として定義する必要がある。現在PartyがGateway内でもRedisで共有されることは確認できる。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [Party構築](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayComposition.cs:211)、[Guild API](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:244)、[倉庫権限と所属の設計](P:/UnityProjects/SeamlessMMO/docs/economy-partitioning-design_20260910.md:97)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | サービスIDとAPI許可表、対象・世代の検証責務、失効とrotation契約。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |

条件付き前提:

条件付きの追加前提はない。採用範囲を広げる場合は依存契約を再評価する。

関連する既存計画:

- [AAA-04既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/04-cooperative-combat.md)
- [AAA-11既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/11-guild-activities.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

データ別の所有者・revision・TTL・再検証点・読取cacheを一覧化する。脱退・追放・接続移動とchat/入場/倉庫の競合順を定める。 presence TTLと権限revisionはRedis物理配置に依存しない論理契約とし、SEP-04の配置選択を前提にしない。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 一つのParty/Guild変更と別Gatewayの読取・配送で、正本からの再同期と古いrevision拒否を統一する。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 二Gatewayで同時招待・承諾・追放・脱退・再接続・通知逆順を実行し、現在権限と表示の収束を確認する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **Socialデータ所有者表、membership/権限revision、presence TTLと再同期契約。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-09-1: 各データに正本・有効期限・更新担当が一意に定義され、ローカルcacheを資産権限の正本にしない。
- [ ] AC-SEP-09-2: 同時変更でも一ユーザーの所属と役職が確定順へ収束し、古いrevisionが復活しない。
- [ ] AC-SEP-09-3: HP/MP等の高頻度情報を永続所属更新から分け、別Gatewayへの再同期が上限内で完了する。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

二Gatewayで同時招待・承諾・追放・脱退・再接続・通知逆順を実行し、現在権限と表示の収束を確認する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-09/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

Partyの一時状態とGuildの永続状態を同じ耐久性とみなさない。所有者切替時は世代を進め、二重writerを残さない。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

Party寿命、Guild/Friendの正本経路、presence表示の遅延、退会時所属処理。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
