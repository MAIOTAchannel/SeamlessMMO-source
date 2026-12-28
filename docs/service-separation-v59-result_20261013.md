# v59 専用KVM限定診断の実行結果

2026-10-13 19:37 JST付近に、新scopeを一度だけ実行した。M02校正・VM作成は未実行。既存サービスへの停止・再起動・設定変更は行っていない。プロジェクト規約は既読のローカルキャッシュに従った。

## 固定入力と実行境界

- scope nonce: `6a913aee64684da2a7701d1972c3a3c4`。消費済み。再実行しない。
- Entry2 SHA256: `16e5120362b76892e17c2dd582fe0f1fa4aad4831ed5a81a9de1189145d2d6af`
- Outer2 SHA256: `229bfcd5eb9098cbae23d70a7d3ce17aa1f33b4e884a5a456368bdc5f468639e`
- Wrapper3 SHA256: `8f0dff1884ea21d09e024e16bb638ff649f4b781d45e54c0cdde76106d4d0c9e`
- Authority2 SHA256: `d987ba59156a6cf83e58a29ca6b1fe1533334e455e8e0e25e367914ecd5e4587`
- purposeは専用の非root KVM API確認に限定。CODE・限定EXECレビュー済み。全資源帰属・VM・M02・Postcheck4の実行承認を意味しない。

直前に全9 source、Entry、Outer、Authority、rolemap、SSH/public recipient、Windows/ProgramData端点、i3 provider・boot・sudoの正確な整数メタデータを照合した。Windows空きRAM 4,496,605,184B、Pドライブ空き1,658,936,336,384B。i3空きRAM 12,190,322,688B、root filesystem空き664,212,783,104B。いずれも当該時点の4GiB条件を満たした。

## 実行結果

全体statusは **Unknown**。`BOOT_Unknown`、BOOT stageは`unit`。unit property照会はstdout741B、stderr0B、rc0、EOF・reapedを記録したが、照会本文は保存されずSHA256のみ残った。Boot13の厳密なproperty比較またはInvocationID検査の不成立まで限定できる。具体的な不一致property名は未確定。

READY・Root・terminal観測はnull。非root KVM API成功は実証されていない。`secret_calls` counterは1。counterはprovider呼出前に増えるため、これだけで呼出完了を証明しない。秘密本文は結果に記録していない。リモートtransportはrc1、stderr435Bのdigestのみで、complete captureはfalse。外側の子プロセスはwait/pollともrc2、stdout2103B、stderr0B、両EOF、reaped、reader thread終了・stream closeを確認した。外側の終了確認を専用unitの後始末成功に読み替えない。PowerShell tool exit1と内側rc2は別の観測である。

保存先は専用worktreeの`tools/service-separation-permission-v59-20261013/`。

|保存物|bytes|SHA256|
|---|---:|---|
|private-outer-result02.bin|3272|90b5e67e091363509636a0a6fec009a5360ff34ae5dc89abb9ad6e284045ed33|
|attempt-6a913aee64684da2a7701d1972c3a3c4.json|296|0f16cf8abff0907eba6c2b86766d9a5e6a54ec6ac2adefd7147e32b7ea7d14d8|

## 保存・実行後照合

実行前136件・実行後の既存147件はいずれもSHA256不一致0。5ディレクトリ/149ファイルの計上は4,086,840B。future reserve65,536Bを保持した。全予約8,327,168Bはprep8,388,608B以内。ただしheap・RSS・i3物理割当の全帰属は未証明であり、容量計上の成立は全資源帰属の成立を意味しない。

実行後の公開SSH読み取りでsudoのSHA・inode等の整数メタデータは固定値と完全一致。i3 provider・bootも固定値と一致した。専用unitをsystemctl showで照会した時点ではnot-found/inactive/dead、MainPID0、対応cgroup不存在。これは現在の観測に限る。unit照会にはautoload作用の可能性があり、実行時の状態や歴史的cleanupの証明には使わない。停止操作は行っていない。

追加のjournal読み取りは3秒の有界照会を試みたがSSH rc1、stderr959Bのdigestのみとなり、失敗原因を特定できなかった。再試行していない。

別のnonloading `list-units --all --plain --no-legend --no-pager`による単発確認はrc0、登録行0、stdout空・stderr0、named fragmentとcgroup不存在だった。SSH両EOF・reader終了・reapedを確認した。この現在観測も歴史的cleanupを証明しない。

## 次の作業と閉じたgate

新scope用のBOOT診断情報保持を準備する。不一致key・期待値/観測値のdigestを有界frame内に残し、厳密なproperty gate自体は保持する。消費済みv59は再利用しない。

連続guardのproducer loss/fence、guest census、署名nft/quota、全writer/flow、host CPU/RSS peak/IO/通信、normal adapterの実測sourceは引き続き未証明。Windows旧8件→4件の4 ID全件と原因も未確定で、ユーザーは保存済み証拠ファイルの場所を把握していない。固定image ID・承認済み計画・固定評価条件・旧証拠は保持する。全gateが成立するまでVM診断とM02校正は開かない。
