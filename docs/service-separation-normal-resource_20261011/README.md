# normal資源接続・専用guest能力確認 2026-10-11

normal資源proofの接続と、実normal構成のownership出力を実装した。専用guestの能力を実測したが、**全帰属gateは未成立、M02校正は未実施（0 run）**。今回のVM実行全体は保存gate失敗で `failed_or_unknown`。部分観測を合格へ昇格させない。

## 接続した内容と検証範囲

- M02の`Program`→factory→`IResourceSampler`/`ResourceProofAdapter`を接続。quiet30・phase180 ticks・DB callback・既存入力guardを保持。現在のlive sourceは明示的unavailableで、全帰属false／全体RSS null／固定expected attempt集合の照合未成立を維持する。
- calibration markerのsource/build hashを厳格な64小文字hexとして渡す。これはcontroller宣言hashであり、Probeが現物closureを再測定した証明ではない。欠測null、静的approvalだけで負荷を許可しない。
- `NormalFixtureAdapter.ExportResourceOwnership()`をnormal setupのJSON `resource_ownership`へ接続。Auth/Progress/ZoneManager/Gatewayの4子PIDと同PIDのadapter/FakeZone/TestGameClientを重複加算せず扱う。観測世代・期待DLL・実host executableと宣言portを分ける。launch/ns/cgroup/listener・PG/Redis外部所有proofは未確定。秘密・argv・環境変数・通信bodyを出力しない。
- 独立レビューでhash末尾LF受理を修正し、owner/marker/variant/source/buildの5拒否caseを追加。Release全M02Probe.Testsは最終**121成功、失敗・skip 0**、重点25成功。capability Pythonの22合成テストもroot実行成功。normal JSON接続追加後はAdapter Release build成功、M02テストlogicに変更がないため全suiteは再実行していない。依存artifactを揃える最終M02Probe.Tests Release buildは0 warning/0 error。
- 設計、実装、独立レビューを分け、r4は準備コードと出力接続のみapprove。今回の新コードでnormal runtime/setupや負荷を起動していない。

M02はnormal Progress直HTTPの固定fixture。実Auth/Gateway/ZoneManager/FakeZone/TestGameClientのnormal adapterと、M02の合格範囲を相互に代用しない。

## 専用guest実測と失敗の境界

新seed capability-v2と新OUT attempt02のみで、既存VM05・旧INPUT/sourceを保持した。noNIC/QEMU KVM、outer networknone/readonly/dropALL、固定PG/Redis literal IDの私有engine取込、31点の旧補助観測を維持。製品・PG/Redis container・normal負荷は未起動。共有command期限450秒＋cleanup150秒の範囲で、実経過131.875秒。outer終了0/OOM false、今回所有containerの削除と全readonly入力hash保持はtrue。

| 実測対象 | 結果と意味 |
|---|---|
| 固定image ID | PG cf78…／Redis ff02…の実inspect IDが固定literalと一致。新normal runtime consumer採用の証明ではない。 |
| 補助RSS | 31点、engine descendantの1秒grid完全、window peak 153,526,272 bytes。guest全体／fixture全体RSSではない。 |
| kernel | 6.8.0-146-generic、Landlock VERSION queryはABI 4。ruleset/policy未設定。 |
| mount | 24 entries、rw flags 23。guest root overlay/data ext4、sealed9p readonly、tmpfsを識別。rw countは全writer数でも全allocated usageでもない。 |
| cgroup | root controller/filesを取得。一部root counter filesは未公開。役割leaf/delegation・全CPU/RAM帰属は未成立。 |
| tool | blockdev/mkfs.ext4/mount/ss/python3の現物hashを取得。nft/quota/repquotaはこのguestの確認pathに未配置。CONFIG_NF_TABLES=m、CONFIG_QUOTA=yなどの設定存在を制限成立にしない。 |
| network | guest初期netnsはloのみ、観測時TCP/UDP tablesにrowなし。単一TX最大約13,600.21 B/s。短命flow／role／OS通信の帰属は未実証。 |
| writer・guest RSS census | race/permission/budgetのいずれかを区別できないunknown、値null。欠測を0へ変更しない。 |

Landlock ABI 4のquery成功だけで通常Gateway UDP flowの制限を主張できない。UDP権利のversion要件は[Kernel公式資料](https://docs.kernel.org/userspace-api/landlock.html)で確認し、実kernel能力と区別する。

**実行開始時の10 container ID集合のうち4 IDが終了時の6 ID集合に見つからず、operation保存gateはfalse。** 有限Docker eventsではkill/die/destroyを確認したが、実行者・原因は不明。今回cleanupコードは所有name/image/label/IDを照合したcontainerだけを削除する。消失4 IDをbaselineから除いて合格にしない。再実行なし。作業turn開始時のlocal6（元の保護4を含む）とi3の23は最終時点ですべて稼働、消失4 IDとは重ならない。この別predicateで失敗を補完しない。

## ホスト層・全writer/flowに残るgate

Windows、共有WSL、outer、QEMU guest、guest各役割は包含関係を持つ。集約値と内訳を二重加算しない。ホストの現在PID・開始時刻・集約working setと包含mapを保存したが、共有WSLの物理資源をfixture分へ切り出す証明は未成立。既存サービスを停止して切り出さない。

現在のmount/FD/socket観測を未知writer/flowの拒否証明にしない。専用workload netns、役割UID/cgroupとsocketの結合、開始前default-deny kernel policy＋loss/resetのないcounter、全writable sinksと実quota／artifact／per-process log hard protectionが必要。OS overlay・daemon・tmpfs・outer・controllerを除外しない。RSSは固定1秒complete scanのwindow peakであり、全時刻短命RSS highwaterという条件を追加しない。採取epochのclassification/race/脱出を閉じる。

次はoperation baseline変化の原因確認、署名済みnft/quota/tool/module入力の準備、専用netnsと役割containmentの限定実装・負例proof、census unknownの説明とhost非重複mapping、live normal consumerのsource/build/input結合。各準備を独立レビューし、fresh fault/quiet/AA/on-offを固定条件どおり満たした後だけM02へ進む。現在はすべての負荷実行gateを閉じている。

## 封印・保持・再開場所

最新producer v17はsource951／artifact664／package54。現物とZIP全memberのSHA不一致0、CRC不良なし、重複/不足/余剰entryなし、package欠測なし。producer作成成功のみで、Linux normal consumer配備／全帰属はfalse。旧v14〜16を上書きしていない。

保護884ファイルは欠落0・承認外変更0。承認された既存source6ファイルのみ変更し、変更前の6コピーが開始snapshotのhashと一致。承認済み24計画・固定manifest・固定image IDs・固定評価条件を保持。root/WT HEAD同一、staged空、commit/pushなし。初回backup verifierはflat名を通常path扱いして0行となったため、その結果を残しv2/v3で名前mappingを訂正して6件照合した。

- [gateと残条件](P:/UnityProjects/SeamlessMMO/outputs/service-separation-normal-resource-20261011/evaluation-gates-v17.json)
- [最終保持確認](P:/UnityProjects/SeamlessMMO/outputs/service-separation-normal-resource-20261011/preservation-final.json)
- [失敗保存gateの調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-normal-resource-20261011/operation-preservation-incident.json)
- [normal adapter r4 source](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/normal-adapter-source-revision15-r4/final-source-hashes.json)
- [専用guest実行結果](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/normal-capability-execution-v15-attempt02/result.json)
- [guest能力の部分観測](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/normal-capability-execution-v15-attempt02/normal-capability.json)
- [producer v17照合](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/verification-v17.json)

規約はプロジェクトのローカル正本AGENTS_20260909-1633.mdとユーザー提示指示を適用。前工程でDrive取得したnaming正本は保存済みhash付きcopyを使用し、独自改変していない。最終証跡の独立レビューを別に記録する。
