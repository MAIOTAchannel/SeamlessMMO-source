# 機能分離・専用実行経路の継続検証（2026-10-11）

承認済み24計画、固定評価条件、固定image ID、既存変更を保持して、専用経路の失敗原因を修正し、新しいscopeで検証した。M02校正は0回。既存サービスを停止する操作、認証・グループの変更、製品・normal構成・VMの起動は行っていない。

## 実行した証明

- V23 frontend → V22 controller：RAM等の事前gateは通ったが、bwrapがUIDを下げる前に1000所有0700の`/out`へchdirし、permission deniedで終了。失敗証拠を保持した。
- V24 frontend：実行前の外部lifecycle変動を検出して中止。Linux runtimeは起動していない。
- V25 frontend → V24 controller：非root UID/GID1000、KVM group991、全capabilityゼロ、NoNewPrivs、専用namespace、KVMのO_RDWRまで観測したが、proc保護mountの照合不足で不合格。成功へ読み替えていない。
- V26：proc保護mountの実体・device・root・read-only flagsを厳密に照合し、metadata限定の実行が成功。所有cgroupの空状態、固定rootfs/入力の前後一致、既存baseline消失0件・外部lifecycle変動0件を確認した。KVM ioctl・VM起動の証明ではない。
- V28：unit専用tmpfsのroot保護receiptとsandboxのdevice/inode・512MiB容量・1000:1000:0700が一致したが、`dd oflag=excl`が不正で書込みprobeを完了できず不合格。所有cgroup空、後処理失敗0、ホスト側placeholder保持は確認した。
- V30：`conv=excl`に修正し、Linux runtimeでは私有領域の実`rw,nodev,nosuid`、1KiBのexclusive作成・読み返しhash・削除まで成功した。Windows frontendのatomic heartbeat更新がPermissionErrorになったため、全体判定は不合格を維持した。Linux側の成功だけで監督gateを合格にしていない。
- 独立probe：新規の公開診断ファイルで、WSLのread handleを開いている間だけWindows atomic replaceがWinError5/errno13になること、閉じた後は成功することを再現した。既存ファイルを試験対象にしていない。
- V32：atomic replaceのsharing errorだけを最大0.5秒・有限回数で再試行し、外部イベント失敗と公開直前判定を同期した。新しいscopeでWindows frontendとLinux runtimeの双方が`metadata_observed_only`に合格。Linux runtimeは5.836秒、frontendは15.078秒。所有cgroup空、ホストplaceholder保持、固定入力前後一致、baseline消失・停止・外部lifecycle・cleanup失敗はいずれも0件。KVM接続、全capsゼロ、専用namespace、private tmpfs 512MiB・1000:1000:0700・実`rw,nodev,nosuid`、1KiB exclusive作成／hash／削除を照合した。満杯時quota拒否・全writer・VM起動・全host帰属の証明ではない。

## ホスト層

Ubuntu rootから可視107 PIDのstat・RSS・I/Oを読めた。これは可視PID namespaceの単発snapshotであり、全WSL/Windowsホスト・peak・1秒grid・fixture帰属の証明ではない。

i3の既存SSHアカウントでは364 PIDのstatを読めたが、user RSSは2/260、I/Oは2/364のみ読取可能。RSS258件、I/O362件は権限拒否のため未確定を維持した。kernelthread104件のRSSは非該当とし、0で補完していない。資格情報本文は出力・複製していない。

## 継続するgate

ホスト層とWindows/VHDX残差、全writer/flow、RSSピークと固定grid、ディスク制限、通信制限、専用guest census、normal adapterのLinux実経路、quiet/fault/AA/on-offは未合格。metadata限定の成功でこれらを代替しない。全gate合格前にM02を開始しない。

V32の最終sourceについて、直接検証43件・frontend/atomic guard検証21件の計64件を実行して成功した。frontendとatomic helperのpyflakesは成功。レビュー担当はコード・proposal・現物ハッシュを独立に確認し、テストは親の提供証拠として評価した。今回の合格はmetadataだけに限定する。

## 証拠と保持

今回の証拠は `outputs/service-separation-direct-resume-20261011`、専用実装・実行証拠は既存fixture worktreeの `IsolationRestrictionsV24/V26/V28/V30/V32` と `restriction-design-*`、`restriction-direct-metadata-*` に追加した。旧scope・旧失敗証拠は上書きしない。未解消gateの時点記録は `remaining-gates.json` と `next-gates-after-private-work.json` に固定し、後の結果で過去の判定を更新しない。

最終保全照合はWindows側1,691ファイル、Linux側34ファイルで変更・消失0件。開始時のlocal 4／i3 23 running IDは全て維持され、両worktree HEADは`fdf4297089a7c8f42112ea5640ba9393a57457b3`、stagedは空のまま。既存サービス停止は発行していない。これは照合対象の端点保持であり、途中の外部lifecycle変動がなかったという意味ではない（V24はその変動で中止した）。

新producer封印V32はsource 1,043、retained artifacts 664、NuGet 54で欠落0。ZIPの全member hash／entry set／重複を検証した。ZIP SHA256は`57624cced34441f5523e3f1775307c1560b9d456dac569df71fae6f5fd190ea0`、181,261,931 bytes。既存binaryの保存であり、新しい製品build・Linux consumer・guestへの投入成功を意味しない。将来guestへ投入する場合は、選択input集合・展開量・filesystem block overheadを固定2GiB条件へ再計上する。

プロジェクト規約はローカル正本 `AGENTS_20260909-1633.md` を使用した。命名規約は引継ぎ済みローカルキャッシュを使用し、Drive正本を更新していない。
