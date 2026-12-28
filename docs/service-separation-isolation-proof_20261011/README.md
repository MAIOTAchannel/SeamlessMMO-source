# 固定image ID隔離実行・資源帰属の続行記録（2026-10-11）

専用KVM guestの私有Docker daemonで、PG・Redisの固定literal image IDを保持するimportを実確認した。31点のidle補助観測とRSS観測コードの補強も完了した。全帰属・normal実配備・評価gateは未成立で、M02校正は0回。承認済み24計画・fixture manifest・固定評価条件を保持する。

## 実確認した隔離方式

署名済みUbuntu minimal noble release-20261008 OS imageのSHA256・cloud-image署名・qcow2 geometryを照合した。QEMUはsigned InRelease→Packages→86 deb→483 ELFへ結合し、8 firmwareを固定package/path/hashのguestデータとして区別、475 nativeの私有実依存と2探索dirのprivate provenance・binary別versionを確認した。QEMU closure archive SHA256は `30f1ba7ef1a06f639ca820e099753bcbefecebfba53bcf597bf73287d75928d6`。

outerはnonroot/cap drop/no-new-privileges/private cgroup/readonly root/NICなしで、deviceは/dev/kvm rwのみ。KVM以外へfallbackしない。guestはNICなし・NoCloud local・readonly public入力と新規owned領域だけを使用する。既存daemonの設定・image tag・serviceは変更しない。起動初期のnetwork待機は実lo-only確認後、新guest内のexact wait-online unitと/run markerだけで省く。[cloud-init 26.1分岐順](https://raw.githubusercontent.com/canonical/cloud-init/26.1/cloudinit/cmd/main.py)、[systemctl v255仕様](https://raw.githubusercontent.com/systemd/systemd/v255/man/systemctl.xml)を根拠にレビューした。

attempt05/seed11は118.5秒で完了した。実cloud-init schema valid、sealed入力・public engine版を照合し、私有containerd image storeへarchiveをimport、inspectのliteral IDを確認した。

| 対象 | 固定IDと実inspect ID（同一） |
|---|---|
| PG | sha256:cf78e76683b9ca8c5733cbbdce6c9262b45b6767934dd0a95e671f9a0fc20685 |
| Redis | sha256:ff02b58f971e7d7d156a1267e283fcbbeee91773b6aa36c49dac28ecfe28eadf |

PG/Redis container・product・負荷は起動していない。新guest私有daemonのみ終了してpoweroffし、所有一時outer containerを回収した。準備方式の実証であり、常駐normal評価環境の配備完了ではない。

## 実測した補助資源と受理境界

31点/30区間の1秒gridはcomplete。私有engineとその子processのsmaps_rollup.Rss sampled window peakは154,226,688 bytes（147.1 MiB）。専用2 GiB volumeのoccupied envelope最大は585,633,792 bytes（558.5 MiB）。namespace/device/ownerを照合したcapacity−statvfs freeの保守的包絡値で、reserved/metadata/deleted-open/tailを含む。個別allocated file usage・active quota・全writerの証明ではない。

lo-only namespaceのrtnetlink IFLA_STATS64 TXを単一cutpointで採取し、RX/vethを二重加算しない。30区間のTX差分は13,600 bytesで、採取時socketは0。idleでもTXは0ではなく、tick間の未知flow denialは未証明。通常loadの全HTTP attempt terminal ledgerは未接続である。

RSSコードには全owned roots snapshot_before→全smaps読取→全roots snapshot_afterのglobal照合を追加した。root/subtree/PID membership/StartTicksの変化、退出・追加・移動・重複・読取失敗・32PID/256entry上限超過は全root Processes=null、aggregate RSS=null。退出taskも含むcgroup CPU累積は独立して保持する。endpoint間の隠れた移動、分類、containment、実PG bindingは未証明。連続/全時間RSS最大という条件は追加せず、固定1秒sampled peakを保持する。

すべての補助観測で attributed=false/load_authorized=false を維持する。guest idle31点はWindows/WSLを含むquiet30受入の代用ではない。資源budget・270分/33pair/66run・閾値・trace・pool上限・image IDは変更していない。

## 未成立gateと次の実装境界

現物参照とhashを結合した [資源proof map v10](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/resource-attribution-gap-v10.md) に7 gateを記録した。旧v9資料も保持する。

- owned PID分類/containment/実PG bindingとnormal phase全tick。
- Windows/WSL/outer/guestのCPU/RSS残差と重複しないcutpoint。
- 全mutable data/WAL/log/artifact writer、allocated usage、active aggregate protectionと各subscope上限。
- 通常topologyの単一TX、未知flow coverage、全HTTP attempt arrival/terminal/bytes。
- fresh DB pool4/最新foreign ledger/queue・lock・acquisition spans。
- normal M02 adapterへの接続、現source/build/input/proofのLinux consumer配備照合。
- 現行fault、quiet30、AA、observer on/off全pair。

normal M02は現在もHostSamplerを消費し、新VM idle collectorへ未接続。不足をnull/falseのまま既存guardへ結合するadapterと、actual ownership/topology/writer inventoryを準備する必要がある。旧quiet失敗や古いfault結果を現行合格へ流用しない。全gate成立まで校正を実行しない。

## 検証・封印・保持

M02Probe.Tests Releaseの全96 tests（0失敗/0skip）、collector29 synthetic tests、QEMU準備35 pure tests、VM/geometry11 pure testsが成功。VM修正のmock検証と各scopeの独立レビューも完了。これらはrepository全suite・normal live acceptanceではない。

producer v14を新規封印：source943件/artifact596件/package54件。現物hash・archive CRC・重複なし・不足packageなしを照合した。archive SHA256 `d0d978515f61a0f0b0a000e50eb6149ee9f0e183d943e3fe4d16be5167a7500a`。Linux consumer/full attributionは未受理。

元の保護427ファイル、旧6 producer archive、HEAD、staged diff、ローカル開始時保護4コンテナとi3既存23コンテナを読み取り照合した。削除したのは所有照合済み新規一時outer containerのみ。native attempt04とVM attempt03では操作開始後の並行running ID集合変化があり、preservation=falseの失敗を保持する。開始時保護4とは別集合で、終了原因は未確定。VM attempt05の実行前後集合保持はtrue。

旧attempt/seed/producer/失敗を上書きしない。VM01 thread作成失敗、02資源gate失敗（container未作成/当時個別値未保存）、03wait-online期限失敗、04guest rootutility探索失敗を保持する。fresh path/owner scopeとexact source/inputの独立レビューで再開する。

プロジェクト規約はローカル正本AGENTS_20260909-1633.mdとユーザー提供共通指示。命名規約はDrive最新日時のnaming-conventions_20260711-1955.mdを実読し、内容を改変せずcache/metadataを保存、Drive正本は変更していない。

## 証跡

- [現gate](P:/UnityProjects/SeamlessMMO/outputs/service-separation-isolation-proof-20261011/evaluation-gates-v9.json)
- [VM実結果](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/isolation-vm-execution-v9-attempt05/result.json)
- [31点補助観測要約](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/isolation-vm-execution-v9-attempt05/auxiliary-summary.json)
- [新producer検証](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/verification-v14.json)
- [96 tests TRX](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011/resource-global-inventory-tests-v14/resource-global-inventory-project-final.trx)
