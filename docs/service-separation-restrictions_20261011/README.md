# サーバー機能分離：制限入力と実測の継続記録（2026-10-11）

状態は限定診断の進展、全実行gate未成立。M02校正は0回。既存の承認済み計画・評価条件・固定image IDは変更していない。

## 実施結果と限界

|項目|結果|残る条件|
|---|---|---|
|元baselineの4 ID消失|3 IDのforce=1 DELETEとtc-dotnet/4.15.0公開識別子をDocker記録で確認。第4 IDはTestcontainers Ryuk名と終了・削除記録を結合|呼出元PID・セッション、第4 IDのAutoRemove設定と正確な終了原因は不明。特定の他スレッドへの帰責はしない|
|nft/quota入力|Ubuntu署名Release→Packages→54 debのSHA/size照合。v19専用exportを新規作成し固定|各バイナリ・module単体の暗号署名を確認したという意味ではない|
|kernel入力|不足していたlibcrc32c/quota_treeを含む5 moduleとprivate libzstdを固定。v19で二重decode、vermagic・依存・provider照合|個別module署名の暗号学的検証は未確定|
|v19 module admission|4 moduleをflags=0でfinit_module成功、既存nfnetlinkは一致確認。taint 0→0|強制ロードは未使用。全network/quota制限成立を意味しない|
|v19 writer|UID70003・capabilities 0・Landlock ABI4。許可roleへの1KiB書込み成功、対象外・symlink・/etcへの書込み拒否|全writerとnormal runtimeへの適用は未実証|
|v19 namespace・SCM|NEWUSER\|NEWNET作成とSCM_RIGHTS recvmsgをEPERMで拒否。受信FDなし、受信後書込みは未実行|legacy fork/vfork/cloneのnative実測は未実施。normal runtimeにこの診断用filterをそのまま適用できるという主張はしない|
|v19 nft・quota|network_probe_failed、fresh_data_deviceでUnknown|専用netnsのnft制限・独立quotaの成立は未実証|
|v19 guest census|FD位置の扱いを修正したがfd_auxiliary_changedが前後で残った|失敗理由を緩和しない。1秒grid・PID世代/lifecycle網羅は未成立|
|v20実装|nft用stateとquota用stateを分離。失敗時cleanup、有限のstage/reason/errno/exit/hash、census変更キー名を記録するコードを作成・封印|guest未起動なので修正効果は未実測|
|ホスト層|Windows/WSL共有層は未帰属。i3はKVMデバイス存在、現principalのread/write不可。sudo -nもpassword required|専用hostと排他的資源帰属の証明、正当なKVM利用経路が必要。認証情報・サービス・host設定は変更していない|

## 実行を受理した範囲

v18：54.390秒の専用guest診断。namespace/SCM受信の回避を実測した失敗証拠として保持。
v19：54.297秒の専用guest診断。上記拒否とmodule admissionを実測。baseline4を保持し、所有コンテナだけを削除。full/normal/load/M02はfalse。

v20 attempt01：3.203秒でforeign_lifecycle_event。監視開始→baseline取得→資源確認→create直前guard拒否の順。owned-operation-journalは空、所有名のコンテナもなし。guest、nft/quota診断、native処理に未到達。

v20のfresh baselineは10 running ID。終了イベントはbaseline内3 IDに対して7件を保存。その後の照合では6 IDが消失。作業開始時の初期保護ローカル4 ID・i3の23 IDとは別であり、fresh baseline全保持と混同しない。resultのpreservation_unknownは元のまま保持する。owned_container_removed=falseは未作成であり、cleanup成功へ書き換えない。

今回の3終了IDにも19:19:28 JST前後のforce=1 DELETEと同SDK公開識別子を確認。呼出元は不明。署名済み入力や専用seedの問題として推定せず、外部lifecycle変動のguardによる中断とする。同じattemptの再実行・イベント除外・baseline弱化はしていない。

## 検証

v19のfocused pure testsは178件。v20変更部分はroot26・census53・policy62の141件が成功。writerはv19の43件結果を保持し、v20で再実行していない。実行前の専用seed/source/input/archive照合と独立レビューを実施。w0_reviewはv19の限定実測とv20のabort判定・証跡整合のみ承認。全資源gateへの承認ではない。

v19 RSSは200,949,760 / 210,030,592 bytesの二時点peek。固定した1秒gridのRSSピークやentire-fixture RSSとは扱わない。固定条件の閾値・試行数・270分予算は変更していない。

保全照合：初期1058・v18・v19を合わせた1391ファイルのSHAに変更/欠落なし。root/fixture HEADとstaged diff、承認済み計画、固定manifestを保持。保護した既存サービスへのstop/restart操作は実施していない。v20 source/seed/seal/abort証拠もimmutable-v20-state.jsonへ追加封印した。コミット・stage・reset・cleanなし。

規約はAGENTS_20260909-1633.mdと既取得のnaming-conventions_20260711-1955.mdキャッシュを使用。今回Drive正本を新規確認したという主張はしない。

## 再開条件

1. 外部Docker lifecycle変動のない、別途レビューされた専用実行経路を確保する。既存サービスを停止せず、foreign IDをbaselineから除外しない。
2. i3など既存許可hostについて、KVMアクセス権のある実行経路とhost/guest/nonfixtureの非重複帰属を証明する。現principalでsudo認証なしに実行できるとは扱わない。
3. v18/v19/v20を保存した別バージョンで、新しいsource/input/seed/attempt・最新baseline・資源確認・具体的runtimeレビューを準備する。消費済みattemptを上書き/再使用しない。
4. nft/quota失敗stageとcensus変更キーを実測し、専用netns、全writer/flow、CPU、1秒RSS、disk、通信を証明する。normal adapter consumerへの接続を確認する。
5. 全帰属・quiet/fault/AA/onoff gate成立後だけ、固定条件のM02校正を開始する。

## 証拠の所在

- root outputs/service-separation-restrictions-20261011：baseline-cause-v1.json、docker-delete-api-observations.json、docker-ryuk-id-binding.json、host-*.json、v20-foreign-delete-observations-v3.json、v20-abort-inventory-v1.json、evaluation-gates-final.json、preservation-final.json、immutable-v18/v19/v20-state.json。
- fixture outputs/service-separation-runner-20261011：restriction-design-v19/inputs-policy/export-attempt01、restriction-execution-v18/v19/v20-attempt01、restriction-design-v20、restriction-vm-inputs-v20、source-input/build-closure/consumed-snapshot-v20。
- fixture tools/service-separation-fixture/IsolationRestrictionsV19 / IsolationRestrictionsV20：消費済みsource。旧IsolationVmと固定成果物も保持。

v20 DELETE抽出のv1/v2はtimestamp接頭辞を解釈できず0件となった途中結果。v3はJSON開始位置を用いて抽出し、該当3 IDへの6記録を取得。v1/v2の0件を「DELETEなし」の根拠に使わない。
