# 資源帰属・専用環境準備の続行結果（2026-10-11）

現行実装の保存と新規環境準備用helperは独立レビュー承認。専用評価環境は部分準備までで、実行gateは閉じたまま。M02校正の実行回数は0。既存サービス停止、承認済み計画・固定条件の変更は行っていない。

## 完了・実測済み

- 専用worktree `P:/UnityProjects/SeamlessMMO-fixture-20261011` でLinux portabilityを追加。Windows構成を保持し、Linuxの厳密なパス／symlink検査、listener検出、私有runtime・producer SDK・package・artifactの閉包検査を実装した。
- Linux資源observerはcgroup累積CPU、host CPU/available RAM、process RSS、所有disk候補、network counterを読み取る。cgroup CPUは退出taskを含む。memory.peakをprocess合計RSSに置換せず、負のCPU残差を0へ丸めない。PIDの前後StartTicksとcgroup所属を再照合し、不一致はunknownへ戻す。
- Docker観測は最大128コンテナを列挙し、owned/backgroundを32系列に集約。個別counter退行とinventory変更を検出し、集約後の系列数ではなく実コンテナ数を報告する。
- 候補ホストi3の新規所有ディレクトリ `/home/maiota/.local/share/seamless-fixture-evaluation/environment-20261011-ea407813d421ede2` にx86_64の.NET Core/ASP.NET Core 10.0.12を準備。337ファイルのhashを照合し、実 `dotnet --list-runtimes` 成功を確認した。元のarm64候補は実行不能で失敗証跡を保全し、別freshpathのv8で準備した。
- 新規user systemd unitのcgroupでcpu.stat、memory.current/peak、cpu/memory/pids controllerを実測。capability unitは処理後collect済み。i3上の実M02Probe・fixture・PGは起動していない。
- PostgreSQL archiveの全18blob、固定OCI index→linux/amd64 manifest→configと11layerを検証。タグなしimportなので既存image tagの置換は行っていない。
- 準備helperはfresh path限定、ancestor symlink拒否、固定image ID照合、dotnet専用展開、exclusive file作成、全件hash/ELF照合、件数20,000・展開512MiB上限、remote 120秒deadlineを備える。最新版helperを既存v8へ再実行してはいない。

## 未解決・実行gateを閉じる理由

1. 固定PostgreSQL daemon IDは `sha256:cf78e76683b9ca8c5733cbbdce6c9262b45b6767934dd0a95e671f9a0fc20685`。i3のclassic overlay2 storeではimport後の実IDがconfig digest `sha256:75f5a96988cdf694a215073c3e9c001b706b371e2f94df3967f2efdec2787f6b` になる。archive内容の同等性は確認できてもliteral ID条件を満たさず、aliasによる代替や固定条件緩和はしない。
2. i3はnewuidmap/newgidmapなし、`unshare --user --map-root-user true` はOperation not permitted、非対話sudoはpassword required。既存daemon設定変更・再起動・host kernel設定変更は行っていない。privileged outer案はhost device/kernel境界が閉じないため採用・起動していない。
3. Linux observerは常にAttributed=false。短命processの合計RSSピーク、daemon/kernel残差、disk metadataとsample間ピーク、HTTP byte ledgerとnetwork topologyの結合は未証明。PG cgroup・disk rootsの実所有provenance結合、RAM観測穴のcoverageも必要。sampled raw値だけで完全帰属を認定しない。
4. Linux consumerのsource/runtime/package閉包の配備・レビュー、現行v7のscoped fault実行、固定quiet30 gateは未実行。i3の低負荷観測（29 CPU interval、p95約8.04%）は候補選定用で、fixtureのquiet30合格証拠ではない。前回v6のquiet30失敗は保持する。

## 検証・保持

C#はProbe70、Portability6、FaultAcceptance6の計82件が成功、警告・エラーなし。Pythonは40件中39成功、1skip（Windowsのphysical symlink作成権限不足）。Linux実collectorやlive受入の成功とは区別する。独立レビューはportability/read-only observerとfuture fresh preparation-only scopeでapprove。完全帰属・校正は未承認。

新しいproducer seal v7はsource923件、artifact590件。封印済みv6や旧runtime/fault証跡を上書きせず保存。rootの保護対象410ファイルのhash不変、HEAD不変、staged diff空を確認。ローカル既存4コンテナ、i3既存23コンテナのrunning ID集合は一致。新規private daemon・専用PG・校正負荷は起動していない。

## 再開条件

まず、固定OCI indexのliteral daemon IDを保持できる隔離Linux実行基盤を用意し、既存daemonやサービスから独立させる。その上で実owned PGのcgroup/disk/network provenanceとRSS等の閉包を証明し、新しいLinux consumer sealを作成して独立レビューを受ける。現行scoped faultと固定quiet30が合格してから、固定した33ペア／66run・合計270分以内のM02校正を開始する。

既存v7/v8のpartial準備ディレクトリにhelperを再実行しない。新しいowner hashとfresh pathで作成し、旧directory/result/zip/manifestは保全する。v6のfault結果をv7の成功として流用しない。タイムアウト、閾値、固定image ID、計測条件を緩めてgateを通さない。

証跡: `P:/UnityProjects/SeamlessMMO/outputs/service-separation-resource-environment-20261011`（evaluation-gates-v7.json、implementation-review-v7.json、fixed-image-transport-proof.json、preservation-final.json、i3-preservation-final.json、python-unit-results.txt）。producer封印とTRX: `P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011`（snapshot-v7.json、verification-v7.json、consumed-snapshot-v7.zip、linux-observer-unit-06、resource-environment-portability-final、resource-environment-fault-final）。

技術仕様の参照: [Linux cgroup v2](https://www.kernel.org/doc/html/latest/admin-guide/cgroup-v2.html)、[systemd delegation](https://systemd.io/CGROUP_DELEGATION/)、[Docker containerd image store](https://docs.docker.com/engine/storage/containerd/)、[Docker rootless prerequisites](https://docs.docker.com/engine/security/rootless/)、[Docker privileged container](https://docs.docker.com/engine/containers/run/)。
