# 専用runner 継続実装・限定故障受入

2026年10月11日。専用worktree `P:/UnityProjects/SeamlessMMO-fixture-20261011` を継続利用。承認済み24計画、W0資料、固定manifest、前工程の記録、元worktreeの既存変更を保持した。ローカルのプロジェクト正本 AGENTS_20260909-1633.md と今回提示の指示を適用。コミット・pushは未実施。

## 完了した変更

- Windows native snapshotで保護されたPIDを含むCPU counterを取得。x64 WorkingSet offset144を独立APIと照合し、PID再利用・終了プロセスなど欠測をunknownにする。
- 所有containerのlabel/image/loopbackを検証し、local Docker Engineのraw CPU・cgroup memory・network・writable layerを1秒間隔で観測。VMのresident memoryとguest charged memoryは重複加算しない。
- HTTPのBusy未受付、DB open前Unavailable、正常commit後Unavailableという単発診断注入、同一ID/hash/body再送、耐久receipt・資産・revision・friend状態のoracleを実装。認可tuple/secret/target/旧consumerの拒否も確認する。
- host・oracle・SQL lock holder・monitorを同一pool4へ統合。観測offでも最小ledgerを保持する。foreign DB connection値は欠測/失敗/overflow/stale時にunknownへ戻す。
- 故障結果4ケースの全集合、違反なし、manifest/controller/Probe/source/build closure/所有run/result hashを校正gateへ結合。旧版・一部ケースだけの証跡を拒否する。

## 検証結果

runner単体26/26、Release Probe45/45、Fault6/6成功。最終buildは警告・エラー0。初回の親統合compile errorは修正し、その失敗記録も残した。source918件、artifact504件、NuGet54件を封印・照合し、不一致・欠落0。v5は実行前レビューまで、最終実行はv6。旧seal/archiveは上書きしていない。

新規所有PostgreSQLでsetup valid、故障4ケース全pass/Violations空。Busyとopen前Unavailableではreceipt/revisionが0→0→1、commit後Unavailableでは0→1→1となり、同一ID/hashの再照合で二重反映なし。認可境界の拒否と耐久状態への無影響を確認した。全SEP05/06の受理にはしない。

実PostgreSQL advisory lockのnormal/social各2状態sampleを観測した。SQLは補助的な状態観測であり、観測間と厳密durationはunknown。前工程の「連続SQL待機を完全復元しなければ必ず失格」は契約にない追加条件だったため適用しない。必須のapplication queue/lock/pool acquisition spanと1秒資源観測は維持し、固定manifest/承認済み資料は変更していない。

## M02校正は未実行

30秒観測で背景CPU p95は79.1475%（上限20%）。初期空きRAM4,885,979,136 bytes、budget1,221,494,784 bytesに対し、最小空きRAM3,302,215,680 bytesはbudget×3未満、減少1,583,763,456 bytesはbudget以上だった。container raw観測は成功、最新DB接続sampleのforeign数0、1回収集最大0.255秒だったが、資源帰属も未完備。

VM/guest overlap、終了process CPU、永続volume disk、log/network peak等はunknown。`attributed=false`を保持した。M02の校正phase開始0、全66ケース、A/A、測定on/off overhead、本番性能判定はnot_run。既存サービス・Editorを停止して条件を合わせる操作は行っていない。

診断forced Busyは実queue飽和の証明ではなく、commit後例外は本物のCOMMIT通信不明の証明ではない。実DB障害・再起動回復・実Unity Client・全W0受理も未実施。以前のnormal adapterの実Auth/Gateway/ZoneManager＋FakeZone確認記録は保持し、今回再実行していない。

## 再開条件

現在の共有環境は静穏・RAM条件を満たさない。固定数値を保持した専用評価環境と、欠測を解消するobserverが必要。共有VM全体をfixtureへ寄せて背景CPUを過少計上しない。専用VM全体の所有を証明する設計でも、重複加算・終了CPU・volume/log/network欠測の解決は別途必要。

再開時は元worktreeの既存変更を保持し、最新のlive port deny、所有image/label/ID、manifest、source/build closureを照合する。コードや成果物を変更したら旧v6承認を流用せず新versionのseal・独立レビューを作る。保存済みrun pathを再利用・上書きしない。fixture tokenをhashから復元しない。新しい限定故障証跡を現入力に結合し、全実行gateを満たしてから固定33pair/66runと270分budget内で校正を開始する。

証跡: [専用outputs](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011)、[fault result](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/runs/m02-qualification-v6/fault_acceptance/result.json)、[resource qualification](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/runs/m02-qualification-v6/fault_acceptance/qualification-resource.json)、[校正遮断判定](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/calibration-denial-v6.json)、[独立レビュー](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/post-runtime-review-v6.json)。

所有PG cleanup exit0、既存4container ID集合は開始・終了で同一。元worktreeの保護対象408ファイルhashとHEADは不変。対象判定の詳細は [verification.json](verification.json)。
