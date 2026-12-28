# Zone journal の所有権と切り替え

## 起動と停止

担当11の host は placement identity に対する ZoneManager の lease を先に取得する。続いて OutboxJournalFiles が同じ root の `<digest>.outbox.lock`、`<digest>.outbox` の順で非ブロッキングの排他 flock を取得する。いずれかに失敗した場合は placement の受付を拒否する。保有した lease は失敗処理で解放する。lock ファイルは停止時にも残す。削除すると別 inode を介して排他が分裂する。

OS ロックは open file description に結び付く。全参照が閉じるとカーネルが解放する。ファイル記述子には close-on-exec を指定する。fork 後の子に記述子を保持させないこと。開く root は存在する絶対ディレクトリとし、各成分をディレクトリ記述子に対して O_NOFOLLOW で開く。journal の新規作成には O_EXCL を使う。

## 新旧の切り替えとロールバック

1. 旧プロセスを停止し、自動再起動も停止したことを確認する。
2. 正常終了時は release の Released を確認する。異常終了なら最後の成功した取得・更新から TTL は30秒。正本 ZoneOutboxLeaseClient.Acquire と RemoteLease._ttl がこの値を要求する。期限は応答の ExpiresUnixMilliseconds で確認する。
3. 同じ identity の新しい所有者が正規の acquire を実行し、有効な期限と正の fencing token を得てから journal を開く。Conflict、NotLive、タイムアウト、サーバー障害では placement の受付を拒否する。check は指定した既存の所有証明を照合する API なので、Invalid だけでは別所有者の不在を証明できない。
4. 同じボリュームで新旧を同時起動しない。ロールバックも現所有者を停止し、解放または期限切れを確認してから旧版を起動する。

Unity 6000.3.21f1 同梱 libil2cpp/os/Posix/File.cpp の130行は FileShare 検査の範囲を現在のプロセス内と明記する。705行からの Open が行う共有チェックと、1115行の明示的なレコードロックは異なる。ZoneDurableOutbox.cs の266行と289行は FileShare.None を指定する。旧 IL2CPP はこの箇所でプロセス間 OS ロックを取得しない。lease を使わない構成に新旧の相互排他はない。Unity の Mono 公開ソースでも file_share_get はプロセスのハッシュ表に device/inode を登録し、share_allows_open がこの表で FileShare.None を検査する。ローカル製品に同梱された Linux Mono バイナリの版一致と実行は未確認。[Unity Mono の Unix ファイル実装](https://github.com/Unity-Technologies/mono/blob/unity-main/mono/metadata/w32file-unix.c#L212)

## 回復時の成功判定

応答済みの操作は残る。未応答でも完全なフレームが残り得る。ヘッダー以降の不完全な末尾だけを権限付きで切り詰める。ハッシュ不一致や連番の飛びは拒否する。担当07の受付は失敗応答や応答喪失を未永続の証拠にせず、同じ event ID の再送で処理を重複させない。上位の配信・受領経路の確認は第2段に含む。

## 検証済みの範囲

OutboxJournalFiles(root, digest, create) は OS ロックを持つ低レベル部品で、journal_fd() は借用記述子。呼出側で lease を検証する。OutboxFiles の3試験は Linux の一時ディレクトリで並行 open、プロセス終了、再作成、リンクと脱出の拒否を確認した。通常・ASan/UBSan の各構成で3件通過。ZoneManager の結合試験では隔離した Redis を用い、運用ボリュームにはアクセスしていない。

ZoneManager の取得条件にも注意が必要。現在の redis_scripts.hpp の outboxlease_acquire は、Active では同じ zone generation の生存登録が必要で、Recovery ではその生存登録があると拒否する。さらに、生存登録を失った旧 Active を Recovery が期限前に引き継ぐ経路がある。事故停止時、旧 lease の期限を記録していなければ旧プロセス停止確認後から丸30秒待ち、正常な取得応答を確認する。単に Recovery が取得できたことから旧 lease の期限経過を推定しない。

GuardianKillOutbox.cs は System.Text.Json.JsonSerializer を使用する。JSON の交換用ベクタはこの serializer から生成する。ZoneDurableOutbox.AcknowledgeTerminal は最古の pending に一致する terminal ack を一度だけ書く。C# 参照コンソールで同じ ack の再実行を拒否し、seal 後の検査で frame=3、issued=1、pending=0、reserved=0、offset=844 を確認した。

担当11は remote ClientJoin2 の受付を拒否する。GatewayConnector.cs:801–805 が初期化失敗を記録し、同:1301,1309,1366 が admission 不在時の受付を止める。ZoneManagerRegistrar.cs:53,74,122 は独立した Start から zone を登録し、同:169,184 は再登録と UpdateStatus を実行する。生存登録に placement の outbox 初期化条件を追加しない。

実運用の RemoteLease は書き込み前後の AuthorityCurrent 呼び出しごとに ZoneManager に問い合わせる。ZoneOutboxLeaseClient.cs:94–105 は残存時間がしきい値以下なら renew、それ以外は check を行う。5秒は更新のしきい値であり、5秒間検査を省略するキャッシュではない。ZoneDurableOutbox.cs:692,698 の検査成功から write と Flush(true)、呼び出し側の再検査までに token の所有者が変わり得る。HTTP 予算は最大5秒だが、ディスクの flush とスレッドの再スケジュールにタイムアウトがなく、この窓の長さにはソース上の有限な上限がない。書き込み前の検査で既に fence されていれば追記を始めず、flush 後の再検査で観測すれば成功を返さない。

## 公開 API

| ヘッダ | 呼び出す側の契約 |
|---|---|
| lease_client.hpp | LeaseClient.acquire に identity と Active/Recovery を渡す。OutboxLease.current はネットワークを待たない。refresh は worker で実行し、5秒または配送時11秒の期限余裕を要求する。validate は検証者専用資格情報を受け取る。release は所有者の token で解放する。 |
| outbox_journal.hpp | outbox_storage_root と outbox_digest で場所を決める。実運用の OutboxJournal には取得済み lease から journal_authority を渡す。reserve はゲームスレッドで待たずに予約し、commit は worker で event sequence を割り当てて保存する。ZoneVisited の event ID は transfer ID と一致する。EnemyKilled の空 ID は commit 時に生成する。再送には保存済み bytes を使う。TerminalAck::validated は recorded、応答 ID、kind 別の outcome を検証する。acknowledge は最古の pending と一致する token を受ける。seal は予約が残る間は拒否する。transport_read は前後の同じ所有証明を要求する。 |
| outbox_journal_files.hpp / outbox_journal_frame.hpp | read_outbox_snapshot は root をたどって読み取り専用で開き、サイズ上限と読取り中の変化を検査する。inspect_journal は末尾不完全を報告する。修復は lease を持つ OutboxJournal の既存 open に限定する。 |
| authority_sidecar.hpp | encode_authority / decode_authority は正本v1の record 本体を扱う。AuthoritySidecar.persist は inactive slot を footer 無効化、header/body、commit footer の3回に分けて同期する。inspect_authority は全体のコピーから両スロットを検査する。checkpoint は current/previous の世代と bytes を保持し、proves で SHA-256（32バイト）を照合する。 |
| persistence_worker.hpp | runtime/identity ごとの FIFO を round robin で実行する。reserve / submit_reserved は queue slot を確保する。submit の write は worker 上、deliver の completion は呼出しスレッド上で実行する。deliver に現行 generation の判定を渡す。request_stop は新規受付を止め、既存依頼を排出する。stopped で排出完了を検知し、fatal で失敗理由を取得する。デストラクタで join する。fatal 例外時には後続の依頼を破棄する。 |
| guardian_outbox.hpp | guardian_outbox_path に persistentDataPath、論理 zone 名、instance key を渡す。GuardianOutbox の operational を確認し、append / mark_attempt / ack を保存後に反映する。due は再送期限を過ぎた entry を返す。ユーザー別 stream と全体 sequence は独立する。 |

### ファイルと所有範囲

実装は `src/outbox_journal.cpp`、`outbox_journal_files.cpp`、`outbox_journal_frame.cpp`、`authority_sidecar.cpp`、`authority_sidecar_record.cpp`、`lease_client.cpp`、`persistence_worker.cpp`、`guardian_outbox.cpp`。公開ヘッダは上の表に挙げた。authority_sidecar_record.cpp は shared codec との placement 照合と checkpoint 用の保存 bytes の保持を担う。

`tests/reference/PersistenceReference.csproj` と `PersistenceReference.cs` が正本リンクと試験時計・lease・障害フックを提供する。`tests/` の各 `*_test.cpp` は単体試験、`*_peer.cpp` は相互読込のプロセス、`*_compare.py` はファイル・判定の比較に使う。lease の再現には `lease_client_compare.ps1` と `lease_client_deadline.py` を使う。

## 第2段の対象

下記16ファイルは計8,846行。行数は SOURCE_MAP.md の担当09欄。工数の実測値はないため、下表の「大・中・小」は比較のための見積もり。

| 対象（Progress/ 以下） | 行 | 依存と難所 | 規模 |
|---|---:|---|---|
| ZonePlacementOutboxRuntime.cs | 2506 | worker の予約、generation、lease、fsync 後の fence、非同期完了と終了の競合 | 大 |
| ZoneLifecycleAuthorityRuntime.cs / ZoneLifecycleAuthorityAdapters.cs | 1675 / 69 | C2 と sidecar の世代を結び、署名済み handoff・permit を検証して書く | 大 |
| ZoneOutboxAdmissionCoordinator.cs / ZoneOutboxLifecycleRegistry.cs / ZoneOutboxRuntimeHost.cs | 485 / 141 / 149 | placement ごとの journal 初期化と join 許可、ready 後の切断 | 大 |
| ZoneGatherPermitRegistry.cs | 795 | 永続 grant/release と frozen request の枠確保、再送・consumer 世代 | 大 |
| ZoneNormalCloseCoordinator.cs | 311 | pending 排出・seal と、相手の terminal ack を突き合わせる | 中 |
| ZoneTransferDrainCoordinator.cs / ZoneTransferSkillHandoffImportCoordinator.cs / ZoneTransferSkillCatalogFile.cs | 213 / 49 / 33 | 世界状態、cooldown、署名検証、送信元と宛先の所有権 | 中 |
| ZoneSourceRetirementCoordinator.cs | 631 | receipt が永続化される前に journal を退役させない | 大 |
| ZoneLifecycleRecoveryDiscovery.cs | 309 | 読み取り専用の探索後に権限を再取得し、identity と証拠の変更を検出 | 中 |
| ZoneLifecycleRecoveryTransportCoordinator.cs / ZoneOutboxEventSender.cs / GatewayZoneEventTransportAdapter.cs | 1162 / 275 / 43 | current peer、lease と event ID を束縛し、応答喪失後の再配送で進行を一度だけ反映 | 大 |

## 開発コンテナでの再現

リポジトリ直下の PowerShell で実行する。参照プロジェクトの生成物は /build/zone-persist-ref に置く。Python 実行ファイルを含まない開発イメージでは、搭載済み libpython3.12 のエントリを呼ぶ小さな実行ファイルだけを作る。

```powershell
$dev='./server-cpp/tools/dev.ps1'
$modules='-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone'
& $dev cmake -S server-cpp -B /build/zone-persist -G Ninja $modules
& $dev cmake -S server-cpp -B /build/zone-persist/asan -G Ninja $modules -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
& $dev dotnet build server-cpp/zone/tests/reference/PersistenceReference.csproj --artifacts-path /build/zone-persist-ref
& $dev bash -ec 'mkdir -p /build/zone-persist/isolated; echo "extern int Py_BytesMain(int,char**); int main(int c,char**v){return Py_BytesMain(c,v);}" | cc -x c - -l:libpython3.12.so.1 -o /build/zone-persist/isolated/python3'
$ref='/build/zone-persist-ref/bin/PersistenceReference/debug/PersistenceReference.dll'
foreach ($b in '/build/zone-persist','/build/zone-persist/asan') {
    & $dev cmake --build $b --target zone_persistence_test outbox_journal_files_test outbox_journal_peer authority_sidecar_peer guardian_outbox_peer lease_client_peer -j2
    & $dev ctest --test-dir $b -R 'OutboxFiles|ZoneDurableOutboxTest|ZoneLifecycleAuthoritySidecarTest|GuardianKillOutboxTest|PersistenceWorkerTest' --output-on-failure
    & $dev cmake --build $b --target seamless-gameshared-test -j2
    & $dev ctest --test-dir $b -R 'GamesharedReference.(ZoneProgressEvents|LifecycleAuthorityCodec)' --output-on-failure
    & $dev env PYTHONHOME=/usr /build/zone-persist/isolated/python3 server-cpp/zone/tests/outbox_journal_compare.py "$b/zone/outbox_journal_peer" $ref
    & $dev env PYTHONHOME=/usr /build/zone-persist/isolated/python3 server-cpp/zone/tests/authority_sidecar_compare.py "$b/zone/authority_sidecar_peer" $ref
    & $dev env PYTHONHOME=/usr /build/zone-persist/isolated/python3 server-cpp/zone/tests/guardian_outbox_compare.py "$b/zone/guardian_outbox_peer" $ref
}
& $dev env PYTHONHOME=/usr /build/zone-persist/isolated/python3 server-cpp/zone/tests/lease_client_deadline.py /build/zone-persist/zone/lease_client_peer $ref
./server-cpp/zone/tests/lease_client_compare.ps1
```

lease 結合試験は ZoneManager 担当が検証用に構築した C# と C++ の実行ファイルを利用する。パスを変更する場合は -CsManager と -CppManager にコンテナ内のパスを渡す。各サーバーに独立 prefix と資格情報を発行し、使い捨て Redis の生存登録だけをテストが操作する。

## 第1段の実測

上のコマンドを Linux x86_64 開発コンテナの通常構成と ASan/UBSan 構成で実行した。テストのファイルは一時ディレクトリに生成した。

| 試験 | 実測 |
|---|---|
| C# 正本をリンクした参照プロジェクト | dotnet SDK 10。ビルド警告0、エラー0。 |
| 担当09の GoogleTest | 通常29/29、ASan/UBSan 29/29。担当09の両ビルドでコンパイラ警告0。gameshared の ZPEV と authority codec の固定ベクタも両構成で2/2通過。既存の Unity の試験は、同じ状態遷移や入力をまとめて検査する C++ ケースと、下記の相互読込ケースに分けて移した。 |
| journal の書式と続行 | header → enqueue → ack → seal の844バイトを全比較。非ASCII identity と固定 UTC、128バイトの UTF-8 敵 ID で双方が発行し、相手が ack と seal を追記して最終ファイルが一致。 |
| journal の回復 | 途中 EOF 16件、1ビット改変16件、hash 再計算済みの連番飛び1件、header・kind・previous hash・ack・seal の意味検査8件。検査状態、拒否理由、修復後ファイルを比較。受理・修復時は pending 全件の保存 bytes、発行済み ID 集合、sequence、seal、予約容量も照合。 |
| journal の障害注入 | 4種の frame それぞれで write 前、write 後、fsync 後の計12回にプロセスを終了。末尾修復は truncate の前後と fsync 後の3回。short write の続行、short write の次の EIO、fsync の EIO も各4回の計12件。EIO で成功応答0件。 |
| sidecar | 2スロット合計29,130バイトを全比較。両言語が第2世代まで生成し、相手が第3世代を書いて一致。初期・更新各3回の write/fsync 直後、計12回の強制終了を照合。header/footer 破損4件、hash 再計算済みの長さ・世代異常2件。 |
| Guardian | 同じ legacy ストリームから非ASCII文字、絵文字、エスケープを含む528バイトが一致。書き手を交換して再起動・再送した882バイトも一致。 |
| lease | C# と C++ の実 ZoneManager で Active と Recovery、更新、check、validate、誤資格情報、解放、旧 token の無効化を試験。別の HTTP fixture で 307 と期限超過を両クライアントに返した4件が成功。 |

C# 正本の `AcknowledgeTerminal` は空の pending への重複 ack を拒否する。再実行しても新たなフレームは生じない。flush 済み・未応答のイベントは再 open 後も同じ bytes を持ち、同じ event ID の再 enqueue は拒否する。実 Gateway と Progress DB の間で報酬が一度だけ適用されること、実 packet から署名と C2 を照合する上位 adapter への配線は第2段で確かめる。C++ と C# の比較にはリンクした .NET 参照実装を使った。Unity Linux ビルドの起動、電源断、実ボリュームでの fsync の耐久性やファイルシステム固有のロック動作はこの試験の対象外。

出力の末尾（対応するコマンドは上の再現手順）：

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)

[33/33] Linking CXX executable zone/zone_persistence_test
100% tests passed, 0 tests failed out of 29
100% tests passed, 0 tests failed out of 2

12 syscall injections matched: short write, short write then EIO, fsync EIO for each frame
8 rehashed header, chain, kind, acknowledgement and seal violations matched
3 repair truncate/fsync process-exit boundaries matched
12 sidecar write/fsync process-exit boundaries matched
4 committed-header / torn-footer corruption cases matched
2 authenticated footer length/generation errors matched
Guardian snapshot matched: 528 bytes
Guardian snapshot matched: 882 bytes
2 clients rejected redirects and honored the 2-second HTTP budget (4 cases)
C# passed acquire/check/renew/validate/release, bad credentials, live conflict, pre/post-flush fencing, journal open after release or TTL
C++ passed acquire/check/renew/validate/release, bad credentials, live conflict, pre/post-flush fencing, journal open after release or TTL
```

ZPEV は gameshared の ZoneProgressEvent codec を使用する。authority record の符号化・復号・単体検証は gameshared の ZoneLifecycleAuthorityCodec を使用する。チェックポイント間の遷移は同ライブラリの ZoneLifecycleAuthorityValidator::is_legal_descendant に委譲する。zone 側は placement identity の照合、スロット、世代の選択、証拠の保存と書き込みを担当する。

共有 codec・validator の切り替え前後で sidecar は29,130バイト全体が C# と一致した。双方が相手のファイルを第3世代まで継続でき、切り替え後も12か所の書き込み・同期境界と6件の破損試験の結果が一致した。

## 第2段の実装・検証記録

16ファイルの現状は直下の対応表、最終結果は末尾の「第2段の元テスト対応と再起動の最終照合」「最終実行コマンド」を参照。途中経過の記録には、その時点の未照合箇所と対象件数を残している。

「実装済み・C# と照合済み」は右欄の経路について直接比較した状態を示す。件数は原版のケースと後続 assertion を対応づけられた下限。リンクした原版の実行数、別途比較した入力数、C++ の GoogleTest 数は分子に含めない。

| C# 正本 | 実装と照合状況 | 元テスト移植済み／原版 | C++ 対応と確認範囲 |
|---|---|---|---|
| ZonePlacementOutboxRuntime.cs | 実装済み・C# と照合済み | 48/48。公開操作列の対応は下表。 | PlacementOutboxRuntime の open、予約、commit/cancel、read_oldest、acknowledge_terminal、request_seal、request_close と shutdown。確定前の失効でも worker が保存した正確な bytes を返す。 |
| ZoneLifecycleAuthorityRuntime.cs | 実装済み・C# と照合済み | 58/58。DB checkpoint、claim、proof refresh、metadata ownership。 | 前スロットは現スロットの証拠として使う。recovery handle は取得した runtime と世代に束縛し、破棄開始で失効する。 |
| ZoneLifecycleAuthorityAdapters.cs | 実装済み・C# と照合済み | 単独 fixture 0件。Transfer、Gather、recovery の packet と実ファイルで比較。 | outbox_authority_adapters.hpp と gameshared の C2、signed handoff、permit。lease の worker 検証と保存時の identity も確認。 |
| ZoneOutboxAdmissionCoordinator.cs | 実装済み・C# と照合済み | 8/8。AdmissionReference | DurableAdmissionCoordinator。Initial の Ready、commit、fsync 後の切断、明示 rebind、activation 完了、重複 receipt を検査。Transfer の全ケースは未確認。 |
| ZoneOutboxLifecycleRegistry.cs | 実装済み・C# と照合済み | 単独 fixture 0件。host 17件と退役16件に含む。 | OutboxLifecycleRegistry の capability、adopt、active lookup、local retirement を host と結合して照合。 |
| ZoneOutboxRuntimeHost.cs | 実装済み・C# と照合済み | 17/17 の操作列。Unity 固有の可視性の reflection は EditMode で確認 | OutboxRuntimeHost::drain_completions が各 coordinator を正本の順序で駆動する。recovery barrier による admission の拒否、停止中だけ読める session snapshot、worker の停止完了を単体試験。具体的な recovery / retirement の復旧証拠は下記の各経路に記載。 |
| ZoneGatherPermitRegistry.cs | 実装済み・C# と照合済み | 35/35 の操作列。GatherHandoff と LegacyRetirement（proof 更新の合流、再試行期限、失効、claim の保持を含む） | PlacementGatherPermitRegistry。容量予約、GrantIntent → Granted → ReleaseIntent → Released、送信拒否後の再キュー、release の tombstone を実装。通常の往復と重複 release は C# と両ファイルが一致。永続化、所有スレッドの完了、送信可能状態を分け、元の5件を移植（下記）。cold recovery の GrantIntent に対する verdict と ReleaseIntent → Released → Draining は下記で検証。 |
| ZoneNormalCloseCoordinator.cs | 実装済み・C# と照合済み | 25/25。lease maintenance は10/10。CloseRetirementBoundary と QueuedMaintenanceInvalidation は各 fsync と owner の失効を検査 | PlacementNormalCloseCoordinator。通常 close の DrainIntent → Draining → seal → DrainReady → LifecycleIntent、重複 Begin、final sequence と retirement ID を照合。attached placement の close lease 更新を実装。5秒周期、11秒の残存期限、peer / cancel / lease / shutdown による失効を確認。退役後も metadata owner が同じ lease を維持し、確認済み receipt の確定後に解放する。 |
| ZoneTransferDrainCoordinator.cs | 実装済み・C# と照合済み | 18/18。#14 の期限判定は担当11による実 UDP の結果を含む。 | PlacementTransferDrainCoordinator が署名、容量、source C2、seal、Ready と Abort、Switch AppliedReceipt を検証。担当11の試験は GATEWAY_SESSION_RECORD.md の「クールダウンの再検証」。 |
| ZoneTransferSkillHandoffImportCoordinator.cs | 実装済み・C# と照合済み | 5/5。PreparedImport、DirectHandoff、DurableAdmissionConnection。 | 実 TransferControl、DurableAdmissionCoordinator と gameshared の ledger を結合。無効な署名で journal を作らず、同一 ACK を再生し、取消後・capability 失効後に stale import を拒否。 |
| ZoneTransferSkillCatalogFile.cs | 実装済み・C# と照合済み | —。単独 fixture なし。Unity 由来64ベクタ | load_transfer_skill_catalog。Unity の64入力の結果と一致。 |
| ZoneSourceRetirementCoordinator.cs | 実装済み・C# と照合済み | 16/16 の操作列。LegacyRetirement が退役待ちの ticket、eviction 後の新 epoch、物理退役後の worker fatal を含む | PlacementSourceRetirementCoordinator。通常 Close の local leave、metadata 移譲、ReceiptReady、Confirmed、Applied と exact AppliedReceipt を実装。recovery の再送・破棄は下記の2地点で両言語を確認。通常の Switch は signed AppliedReceipt まで確認。sidecar を持たない旧 journal の退役・receipt 再送・上限・lease 喪失は下記で確認。 |
| ZoneLifecycleRecoveryDiscovery.cs | 実装済み・C# と照合済み | 15/15。DiscoveryReference、DiscoveryMutation、DiscoveryLineage | discover_outboxes。lease を取らず両スロットの commit、identity、generation を照合。有効候補、foreign、lineage mismatch、欠損、symlink、不正名・サイズ・容量および lock パスがディレクトリ・シンボリックリンクの場合を含む15通りを C# と照合。 |
| ZoneLifecycleRecoveryTransportCoordinator.cs | 実装済み・C# と照合済み | 14/14。ColdRecovery、SavedDrainIntent、RecoveryWorkerFence、RecoveryRefreshStage。 | BootstrapHello から exact Completed までを照合。Active から Confirmed までの9地点で相手言語の process が復旧。 |
| ZoneOutboxEventSender.cs | 実装済み・C# と照合済み | 12/12。SenderReference | OutboxEventSender。保存 bytes・attempt・fence・peer の照合、11秒の proof 更新、5秒の送信再試行、durable terminal ack。切断後の同一 bytes 再送と旧 peer・誤 token の拒否を試験。 |
| GatewayZoneEventTransportAdapter.cs | 実装済み・C# と照合済み | 単独 fixture 0件。sender 12件、担当07/11の event channel の試験。 | OutboxEventSender の transport callback、Gateway の世代付き peer、ReliableOrdered と packet capacity。C# は Unity の Server、C++ は event channel へ渡す。 |

担当07は認証した接続ごとに OutboxConnection を作り、切断で失効した同一の capability を detach_committed に渡す。公開ヘッダ outbox_coordinators.hpp の GatherPermitRegistry、SourceRetirementCoordinator、TransferDrainCoordinator、DurableNormalCloseCoordinator、LifecycleRecoveryTransportCoordinator は受信と送信結果の契約。既定の暫定メソッドはパケットを確定しない。通常 close を動かすには outbox_normal_close.hpp の PlacementNormalCloseCoordinator を使う。担当08のゲームイベントは PlacementOutboxRuntime::submit_event に渡し、成功を返した場合だけ sender.submitted(placement) を呼ぶ。担当11は C# の ZoneOutboxRuntimeHost.cs:121-131 に従い、毎フレーム、admission の期限検査 → storage の完了 → recovery・gather・normal close・source retirement・transfer drain → admission の次の persist → sender の順に処理する。停止時の順序は同:144-147。停止と復旧の統合が済むまでは本番の admission を有効にしない。

相互比較は新版のテスト専用ディレクトリ内で行った。参照プロジェクト LifecycleReference.csproj は、Unity の Progress のうち21ファイル、Unity の GatewayControlPackets.cs、共有転送・回復プロトコルを直接 Link する。

```powershell
& $dev dotnet build server-cpp/zone/tests/reference/LifecycleReference.csproj --artifacts-path /build/zone-persist-ref --disable-build-servers -m:1
& $dev bash server-cpp/zone/tests/reference/outbox_admission_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/bin/LifecycleReference/debug/LifecycleReference.dll
& $dev bash server-cpp/zone/tests/reference/outbox_discovery_compare.sh /build/zone-persist/zone/zone_discovery_compare /build/zone-persist-ref/bin/PersistenceReference/debug/PersistenceReference.dll
```

```text
Initial Ready, durable Active, receipt, duplicate, journal and sidecar matched
Normal CloseReady, duplicate Begin, final sequence, sealed journal and sidecar matched
Gather grant/release retry and tombstone matched, including journal and sidecar bytes
15 discovery outputs matched
```

### 第2段の API 照合と引き継ぎ

- **担当07** は認証済み capability を渡して request / release / claim を受け付ける。GatherPermitRegistry::pending_outbound_count_for_drain() は C# の ZoneGatherPermitRegistry.cs:353 に対応し、具体実装はその時点の queue_.size() を返す。GatewayConnector.cs:2256 と同様、drain 開始時に一度件数を取得し、最大でその件数だけ dequeue する。実際の reliable enqueue の成否を各 completion に一度渡す。失敗で再度キューに入ったものは次の drain で処理する。
- **担当08** は durable admission の active snapshot とゲームイベントの C2 を照合し、submit_event が受け付けた placement を host.notify_event_submitted に渡す。Initial の保留中にイベント経路を開く場合は mark_initial_admission_event_path_opened を呼ぶ（ZoneOutboxAdmissionCoordinator.cs:161）。
- **担当11** は runtime、registry、各 coordinator を構築し、それらが有効な間だけ OutboxRuntimeHost を使う。毎フレーム host.drain_completions() を呼ぶ。終了時は request_shutdown() のあと shutdown_completed() まで同じ drain を続ける。worker の最後のジョブが journal / sidecar / lease の所有権を解放する。回復が必要な設定は recovery を接続する。null は正本どおり admission を開く意味になる。

Gather / normal close / source retirement / transfer drain について C# の internal と public のプロパティ・メソッドを照合した。source retirement と transfer drain には受信・再送・退役に用いる署名があるが、具体的な状態機械は未実装。recovery の診断プロパティと TraceForTests 相当の observer を公開した。observer を呼ぶ実装は recovery transport に残る。admission の件数、event path の記録、active snapshot の読み取りは durable_admission.hpp にある。transfer import の取得・解除は担当07の TransferControl と gameshared の ledger を経由する。C# のホストの Attach 系メソッドは C++ の OutboxRuntimeHost::Coordinators コンストラクタ引数に対応する。

通常の実行結果は 8/8（4スイート）。うち1件は recovery barrier と shutdown snapshot、5件は fsync 後の接続の組み合わせと normal close / gather を含む。discovery の15件は候補と診断の照合であり、cold restart 後の sender 再開・exact proof の受理・破棄はまだ試験できていない。freeze 中の zone 切り替えに関わる source retirement、transfer drain と recovery transport を完了するまで、第2段全体の受入は未達。

### この区切りで実行した検証

開発コンテナ内で順に実行した。通常ビルドの検証用コピーは /build/zone-persist/close-stage、サニタイザは共有ツリーのソースを使った。asan/CMakeCache.txt の SEAMLESS_SANITIZE は ON。通常の host-test-build.log とサニタイザの phase2-asan.log で warning: はともに0件だった。

```bash
b=/build/zone-persist
r=/build/zone-persist-ref/bin
ref=/src/server-cpp/zone/tests/reference
cmake --build "$b/close-build" --target zone_progress_lifecycle_test zone_discovery_compare -j2
"$b/close-build/zone/zone_progress_lifecycle_test"
cmake --build "$b/asan" --target zone_progress_lifecycle_test zone_discovery_compare zone_persistence_test -j2
"$b/asan/zone/zone_progress_lifecycle_test"
"$b/asan/zone/zone_persistence_test"
bash "$ref/outbox_admission_compare.sh" "$b/asan/zone/zone_progress_lifecycle_test" "$r/LifecycleReference/debug/LifecycleReference.dll"
bash "$ref/outbox_discovery_compare.sh" "$b/asan/zone/zone_discovery_compare" "$r/PersistenceReference/debug/PersistenceReference.dll"
bash "$ref/outbox_restart_discovery_compare.sh" "$b/close-build/zone/zone_progress_lifecycle_test" "$b/close-build/zone/zone_discovery_compare" "$r/PersistenceReference/debug/PersistenceReference.dll"
```

```text
[==========] 8 tests from 4 test suites ran.
[  PASSED  ] 8 tests.
[==========] 26 tests from 4 test suites ran.
[  PASSED  ] 26 tests.
15 discovery outputs matched
Initial Ready, durable Active, receipt, duplicate, journal and sidecar matched
Normal CloseReady, duplicate Begin, final sequence, sealed journal and sidecar matched
Gather grant/release retry and tombstone matched, including journal and sidecar bytes
3 native checkpoints rediscovered by C# and C++ in fresh processes; file hashes unchanged
```

再起動試験の3点は active、通常 close の LifecycleIntent、permit の Released。それぞれ C++ が生成した2ファイルを新しい C# と C++ のプロセスが読み、候補・世代・digest の出力と読取前後の SHA-256 を照合した。recovery lease 取得と sender 再開以降の収束は未試験。テスト用の source retirement cleanup 注入（ZoneSourceRetirementCoordinator.cs:74–75）、既知の durable permit への復帰（ZoneGatherPermitRegistry.cs:720）、normal close の退役後の lease maintenance は残件。元の Unity テスト全件の移植は完了していない。

### 通常 close の lease 更新と正本テストの実測

ZonePlacementOutboxRuntime.cs:148–285,1539 に対応して、受理済み Begin の placement・C2・retirement ID ごとに更新を1件だけ登録する。所有スレッドの pump が単調時計で5秒を計り、worker が11秒以上有効な active proof を要求する。worker の前後と完了時に lease token、identity、authority の世代・phase を照合し、前回の holder / request と違う proof は破棄する。peer の認証判定は所有スレッドで行い、切断・rebind・cancel・shutdown の後は旧 revision の完了を採用しない。担当07の begin の署名に変更はない。source retirement の detached metadata owner への更新責任の引き継ぎは未実装。

通常・ASan/UBSan ともに既存8件と追加7件の15件が通過した。追加ケースは正常な再更新、peer 喪失、cancel、lease 喪失、shutdown、残存期限不足、rebind。worker の手前にゲートを置き、同一周期の pump を20回呼んでも更新が1本に限られることを検査した。

```bash
b=/build/zone-persist
cmake --build "$b/close-build" --target zone_progress_lifecycle_test -j2
"$b/close-build/zone/zone_progress_lifecycle_test"
cmake --build "$b/asan" --target zone_progress_lifecycle_test -j2
"$b/asan/zone/zone_progress_lifecycle_test"
# 両方の末尾
# [==========] 15 tests from 4 test suites ran.
# [  PASSED  ] 15 tests.
```

元の Unity EditMode テストのうち10 fixture を、Unity Editor を起動せず正本の C# と一緒に Link して直列実行できるようにした。NUnit のアサーションには Unity のパッケージに入っている DLL を使う。次のコマンドは開発コンテナ内で実行する。fixture 名または Fixture.Method を exe の引数に渡すと単独で再現できる。transfer drain fixture は GatewayConnector に、host fixture は EntityHealth に依存するため、この10 fixture には含まれない。

```bash
n=(/src/unity/Library/PackageCache/com.unity.ext.nunit*/net40/unity-custom/nunit.framework.dll)
dotnet build server-cpp/zone/tests/reference/LifecycleReference.csproj -p:RunOriginalFixtures=true -p:NunitFrameworkPath="${n[0]}" --artifacts-path /build/zone-persist-ref/fixtures --disable-build-servers -m:1
dotnet /build/zone-persist-ref/fixtures/bin/LifecycleReference/debug/LifecycleReference.dll
# Original C# fixtures: 236 passed, 5 failed
```

C# 正本の内訳は gather 30/35、authority runtime 58/58、discovery 15/15、recovery transport 14/14、normal close 25/25、close lease maintenance 10/10、admission 8/8、event sender 12/12、placement runtime 48/48、source retirement 16/16。これは移植元の実行結果であり、C++ への全ケース移植は残る。

Gather の失敗5件を別々のプロセスでも実行した。ZoneGatherPermitRegistryTests.cs:176,442,671,717 の4件は単独でも失敗し、585 の1件は単独で通過した。前者は worker が Authority.Current を Granted または Released にしたのを待ち、次の所有スレッドの完了処理による outbound enqueue まで済んだことを期待している。後者は worker の authority 更新直後に runtime.DrainCompletions() が1件以上を返すことを期待している。正本の PersistLifecycleAuthorityWorker はファイルへの永続化と QueueCompletion を別々に行い、GatherPermitRegistry.Advance はさらに所有スレッド上で実行される。テストの元ファイルは変更していない。

### Gather の永続化と送信キューの順序

C# 正本は ZonePlacementOutboxRuntime.cs:1746–1753 で、worker が sidecar に persist してから完了をキューに入れる。所有スレッドが runtime の完了を処理したとき、ZoneGatherPermitRegistry.cs:627 の CompleteLifecycle は記録した phase を受け渡す。registry の次の DrainMainLoop で Advance が phase を照合し、Granted の grant（同:557）または Released の receipt（同:587）をキューへ入れる。worker が完了をキューに入れる前に peer が切断する場合も、runtime の完了と registry の drain の間に所有スレッドの操作が入る場合もある。C# の当該経路は自前の Thread、lock、明示的な drain を使う。UnityEngine の代替、SynchronizationContext、明示的なスレッド優先度はこの経路にない。

参照コンソールの `gather-order` は、正本の fixture が作った runtime で所有スレッドの drain を一段ずつ進める。同一の C# プロセスで Granted を観測し、重複 request が grant を返さず、outbound が空であることを確認。runtime の完了処理直後にも同じ結果だった。registry を一度 drain すると exact grant が1件だけ出た。これにより順序の窓を実証できた。コーディネーターが Unity 6000.3.21f1 EditMode で3回実行した結果は、順に35/35、35/35、34/35。この worker が P:\Temp\cstocpp-zone-records\editmode-gather\run3.xml を読み取り専用で確認した。失敗は OutboundHandoffBackpressureRetainsGrantAndReleasedReceiptCharge、ZoneGatherPermitRegistryTests.cs:671 の最初の TryDequeueOutbound（Expected True, But was False）。.NET 参照で再現した4箇所のうち :671 と同一の assertion である。残りの :176、:442、:717 の失敗はこの Unity の XML にはない。外部 .NET は全体236/241、Gather 30/35、5件を個別プロセスで再実行すると4件失敗。Unity の中でも永続化を観測した直後の dequeue に失敗するため、既存 C# テストに実行タイミングへの依存がある。スケジューリングや負荷別の発生率は未測定。元のテストと正本は無変更。

```text
$ dotnet /build/zone-persist-ref/fixtures/bin/LifecycleReference/debug/LifecycleReference.dll gather-order
durable Granted: no outbound or duplicate grant
runtime completion: no outbound or duplicate grant
registry drain: one exact grant
```

C++ の publish テストヘルパーは同一 placement の worker FIFO に読み取りを置き、sidecar の実際の phase を取得する。その後、runtime 完了の前後で outbound が空であること、grant の重複要求や通常 release が早く成功しないこと、Released でも receipt を引き渡すまで枠が残ることを検査する。5件目はその窓で旧 peer を切断し、検証済みの後継 recovery claim だけが release を進められることを検査する。各テストは一時ディレクトリ内の実ファイルを使う。

以下の行番号は左が Unity の ZoneGatherPermitRegistryTests.cs、右が tests/outbox_gather_handoff_test.cpp。各行群の assertion は同じ順に実行する。C++ は型・optional・completion の有無も使用前に検証する。

| C# の起点 | C# assertion の行 → C++ の行 | 確認する結果 |
|---|---|---|
| 176 | 174,176 → 755–760。189,191,192,194–197 → 766–772。199–202,204,206,207 → 773–779。217,218,220,221 → 781–784。229–231,234,236,238–241 → 788–801 | grant 保留後に recovery claim が旧権限を fence。unbind は枠を保持し後継 claim は冪等。release・tombstone の permit ID と hash が一致。 |
| 442 | 440,442 → 804–809。446,449,451,452 → 811–815。457,459,462–465 → 819–826 | live peer の置換拒否、lease 喪失中の非公開と再キュー、切断後の exact rebind、同じ permit と枠1件。 |
| 671 | 669,671–673,677,678,681,682 → 829–844。685,687–689,693–696,698,699,701–703 → 846–866 | grant と receipt をそれぞれ二度 ACK。lease 喪失中は枠を維持し、復帰後に同じ ID を再送。receipt 受理後のみ枠がゼロになり replay が可能。 |
| 717 | 713,715,717,719 → 869–879。724–726,730–732 → 884–893 | 旧 peer の存続中は terminal delivery を渡さない。再接続後の一度の正しい completion で枠を返し、重複・古い completion は無効。 |

### admission の停止と担当07の接続

GatewayConnector.cs:545–554 と同じ順で AdmissionCoordinator::dispose、保留中の remote join の中止、OutboxRuntimeHost::request_shutdown を呼ぶ。DurableAdmissionCoordinator::dispose は owner thread で複数回呼べる。未配信の worker 完了を無効にし pending・results・activations・gameplay を消去してから host から detach する。既存の C++ 経路では cleanup proof の独立したキューは保持していない。停止後は commit の重複 receipt、cleanup ack、active snapshot、event の受理を拒否する。ActiveLifecycleCount は C# と同じく registry の診断値で、host が停止するまで保持する。host 単独での shutdown でもこの順序で admission を閉じる。gather・normal close・source retirement・transfer drain・recovery transport は全て dispose の入口があり、通常 close の退役は下記の実装を使う。transfer と recovery は残件。

### Source retirement と detached lease

担当07・11は outbox_source_retirement.hpp の PlacementSourceRetirementCoordinator に PlacementOutboxRuntime、OutboxLifecycleRegistry、GatherPermitRegistry、OutboxEventSender のポインタ、最大 obligation 数の順で渡し、OutboxRuntimeHost::Coordinators.retirement に登録する。ホストと同じ所有スレッドの毎フレームの drain_completions() が retirement.drain_main_loop() を呼ぶ。通常の CloseReady が認めた exact request は retirement.request で受理してから close.notify_source_retirement_accepted に渡す。担当08による local leave の実行は claim_local_retirement の claim が requires_local_leave のときだけ。失敗は abort_local_retirement、成功は同じ claim で complete_local_retirement。最初の成功で local leave の実行は済むが、receipt を送れるのは ReceiptReady が永続化されて次の claim が渡った時点。07 は repeat confirm、Applied の送信許可、旧 peer の失効、exact AppliedReceipt を同じ coordinator に渡す。

通常 Close で LifecycleRecorded と RetirementAccepted を順に flush してから journal と .lock を閉じる。sidecar と lease は placement 世代ごとの metadata に保持し、5秒周期で残存11秒以上の proof を取る。permit・sender・registry の cleanup が済むまで local leave は渡さない。Confirmed の flush を受け取ってから Applied を生成する。Applied は同じ peer か、旧 peer の失効後に rebind された接続でのみ送信できる。誤った receipt は obligation を保持する。復旧専用の Confirmed 処理と Switch の全経路の検証は残件。

開発コンテナで順に実行。Gather の同期点と dispose の区切りでは通常・ASan/UBSan とも 21/21、GatherHandoff の5件を通常構成で各20回通過。retirement の追加2件は runtime の detached metadata と通常 Close の coordinator。通常23/23、ASan/UBSan 23/23、サニタイザのビルドログの warning は0件。引き継ぎ時の未検証 transfer 用変更は2ファイルとも c186195a の内容へ復元し、共有ツリーで通常の再リンク・23/23の通過を確認した。

```text
cmake --build /build/zone-persist --target zone_progress_lifecycle_test -j2
/build/zone-persist/zone/zone_progress_lifecycle_test
[==========] 23 tests from 5 test suites ran. (574 ms total)
[  PASSED  ] 23 tests.
cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j2
/build/zone-persist/asan/zone/zone_progress_lifecycle_test
[==========] 23 tests from 5 test suites ran. (991 ms total)
[  PASSED  ] 23 tests.
```

C# 正本の通常退役と C++ の通常退役に同じ tuple / retirement ID を与えた。双方で receipt の再送、Confirmed 前の Applied の拒否、exact AppliedReceipt による obligation の解放を照合した。再起動した C# の読み取り専用 ProbeExisting に双方の sidecar を与え、各実行で実際に返した receipt ID が両スロットと一致することを確認した。実行ごとに異なる receipt GUID のみ固定値に置換して、直前の ReceiptReady と最新の Confirmed の両レコードの canonical bytes を比較し、journal はそのまま cmp した。比較に使った Mode は LifecycleReference.cs の retire / retire-proof。

```text
bash outbox_source_retirement_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/retire/bin/LifecycleReference/debug/LifecycleReference.dll
Normal retirement matched: sealed journal bytes, ReceiptReady and Confirmed checkpoint bodies, receipt replay and final AppliedReceipt
```

### Transfer drain の正本18ケース

Unity 6000.3.21f1 EditMode の run1.xml（P:\Temp\cstocpp-zone-records\editmode-transfer-drain）で18/18成功。独立した .NET コンソールは同じ fixture を Link し、17件を実行した。TrustedReauthenticationCannotClaimRetainedReadyAndCooldownDeadlinesNeverShorten は Unity の GatewayConnector の cooldown 実装を呼ぶため、EditMode の結果を使用する。

```text
dotnet /build/zone-persist-ref/switch/bin/LifecycleReference/debug/LifecycleReference.dll ZoneTransferDrainCoordinatorTests
ZoneTransferDrainCoordinatorTests: 17 passed
Original C# fixtures: 17 passed, 0 failed, 1 Unity EditMode only
```

担当07・11は outbox_transfer_drain.hpp の PlacementTransferDrainCoordinator(runtime, registry, key, maximum) を生成し、OutboxRuntimeHost::Coordinators.transfer に渡す。key は復号済み32バイト。所有スレッドで host.drain_completions() を毎フレーム呼ぶ。担当07は begin / abort / dequeue / authorize_control を同じ peer capability で呼ぶ。resolve_switch_retirement が認めた request を source retirement に渡し、confirmed receipt の取得後に apply_retirement、再接続は rebind_applied、署名付き receipt の受理は complete_applied_receipt。外側の転送 ID と source tuple の直前の転送 ID は独立に保持する。

新規の通常ビルド2ケースで deferred abort、peer 交代、signed Ready の再送、Switch の local leave と confirmed replay、exact AppliedReceipt による解放を確認した。C# 正本と C++ で同じ handoff を送り、LifecycleIntent の journal、sidecar の両スロット、Ready のパケット全バイトを cmp した。初回の差異は Ready の SourceEntityId の既定値。C# に合わせて -1 を設定後、3ファイルが一致した。

```text
bash outbox_transfer_drain_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/switch-trace/bin/LifecycleReference/debug/LifecycleReference.dll
Switch matched at LifecycleIntent: sealed journal, sidecar with exact signed handoff, signed Ready packet
```
新規の transfer 2 ケースは共有ツリーの ASan/UBSan でも 2/2 成功（144 ms）。

### 再起動時の BootstrapHello と最初の owner binding

outbox_recovery_transport.hpp の PlacementRecoveryTransportCoordinator(runtime, options, acquire_recovery, clock) は OutboxRuntimeHost::Coordinators.recovery に登録する。options は journal と sidecar の root、最大 placement 数、discovery の総読み取り予算。既定の retry は5秒、resend は2秒、期限更新の開始は残り20秒。acquire_recovery は指定 identity の Recovery lease から JournalAuthority を作る関数。lease の取得とディスクの open は persistence worker で行う。07 は登録確定時に bind、失効時に unbind、tick の前に update_registration を呼ぶ。host.drain_completions() の後で dequeue_outbound() の peer に送る。receive が受けた初回の OwnerBindingReply を検証し、同じ peer 世代と sidecar の証拠、Recovery lease を worker でも照合してから recovery ID を確定し RecoveryOffer を送る。claim ACK 以後の検証は次節に記録した。

新しい runtime で旧 runtime のファイルを開き、ordinary API がその placement を操作できないこと、再送の digest、peer 交代、proof の revision 更新、古い peer / 誤った digest / 別の sidecar 世代の拒否、重複した owner reply、次の Offer が直前の checkpoint を証明することを確認した。正本 C# は C++ から送る BootstrapHello の実バイトを復号し、C++ の request digest と記録済みの authority を検証した。

```text
bash outbox_recovery_hello_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/bootstrap-trace/bin/LifecycleReference/debug/LifecycleReference.dll
[  PASSED  ] 1 test.
C# decoded the native BootstrapHello and matched its request digest and checkpoint
```
共有ツリーの ASan/UBSan でも ColdRecovery の新規1ケースが成功（27 ms）。

### Recovery claim、保存イベントの再送と破棄

担当07は受信 peer と元のパケットを on_claim_ack、on_lifecycle_command、on_recovered_event_ack、on_owner_binding_reply に渡す。ACK 処理後の次世代は persistence worker の完了を host.drain_completions() で受けた後に送信できる。claim と checkpoint に使う phase など5種類の wire 名と correlation ID は gameshared の lifecycle_authority.hpp にある lifecycle_wire_name と lifecycle_correlation_id を使用する。

ColdRecovery の2ケースで、古い peer と異なる registration の拒否、Active に保存済みのイベントを持つ journal の再起動、CloseBegin で journal の位置を authority に取り込むこと、連続する8世代の checkpoint を検査した。Draining の再送は同一の保存バイトと digest を持ち、未記録・別 claim・別バイト・別 peer・未知の outcome を拒否した。正しい ACK を重ねて送っても追加の ack は書かれない。Confirmed の間はファイルが残り、同じ retirement と checkpoint の Completed を受けた後に sidecar、journal、lock が消えた。

C++ が checkpoint 完了後に残した2組のファイルを別の .NET プロセスで開いた。C# の正本は Draining で同一の保存済み ZPEV を再送し、ACK から最終 sequence 1 で seal した。Confirmed は以前の recovery ID と generation を維持して再送し、RecoveryCompleted で全3ファイルを削除した。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
zone_progress_lifecycle_test --gtest_filter=ColdRecovery.*
[  PASSED  ] 2 tests.
bash outbox_recovery_restart_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/claim-resume/bin/LifecycleReference/debug/LifecycleReference.dll
C# resumed native Draining generation 6
C# resumed native Confirmed generation 12
cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test seamless-gameshared-test -j2
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=ColdRecovery.*
[  PASSED  ] 2 tests.
/build/zone-persist/asan/gameshared/seamless-gameshared-test --gtest_filter=GamesharedReference.LifecycleWireNamesAndCorrelation
[  PASSED  ] 1 test.
~~~

### 旧 journal の退役と担当11向けの診断

PlacementOutboxRuntime::open_legacy は明示した identity の journal だけを active lease で開く。対応する sidecar が存在する場合や、その有無を判定できない場合は失敗する。旧 journal で Gather の耐久 permit は取得できない。退役は sealed、最終 sequence と ACK が一致し、未処理の ticket がなくなってから始める。worker で journal と lease を閉じた後、permit、sender、registry を順に退役し、local leave の完了時に receipt を返す。旧形式の Switch は正確な confirm を再送しても確定済みの receipt を再利用する。Close は正確な AppliedReceipt まで枠を保持する。

担当11は outbox_retirement_diagnostics.hpp の SourceRetirementDiagnostics::snapshot() で、プロセス全体の42個の int64_t カウンターを値として取得する。添字は SourceRetirementEvent の列挙順で、source_retirement_event_labels が C# と同じメトリクス名を返す。各値の読み書きは atomic。複数の値を読み取る間に新しいイベントが発生し得る点も C# と同じ。所有スレッドで収集する16段階の gauge は引き続き copy_diagnostic_stages を使う。GatewayConnector 側16箇所の加算は担当07へ引き継いだ。

通常と ASan/UBSan で新規11ケースが通った。C# の SealedExactRequestPhysicallyRetiresOnceAndKeepsStableReceiptUntilExactConfirm と同じ操作列を C++ で実行し、ラベルと度数の42行を diff した。別の試験で reader が集計中に writer が4096回加算し、観測値が単調で最終値が一致した。lease の明示解放が例外を投げた場合は lifecycle を残し、receipt は発行しない。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
zone_progress_lifecycle_test --gtest_filter='LegacyRetirement.*:RetirementEvents.*'
[  PASSED  ] 11 tests.
bash outbox_retirement_events_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/legacy-events/bin/LifecycleReference/debug/LifecycleReference.dll
Matched 42 source retirement event labels and counts
cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j2
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter='LegacyRetirement.*:RetirementEvents.*'
[  PASSED  ] 11 tests.
~~~

### 保存済み ZoneVisited の後の Switch

ZonePlacementOutboxRuntime.cs の NextTransferDrainRecord に合わせ、Active から DrainIntent に進むときは直前の authority に記録した outbox の位置をそのまま引き継ぐ。続く Draining は実際の journal の位置を記録する。C# と C++ で同じ ZoneVisited を enqueue し、NoChange の terminal ACK を受けてから同じ handoff で Switch した。C++ は DrainIntent の LastIssuedSequence が 0、Ready の FinalEventSequence が 1 であることを確認した。C# が作った journal、sidecar、署名つき Ready の3つのファイルが C++ とバイト単位で一致した。ASan の初回は、作業コピーの日時を保ったまま共有ツリーに反映したため、既存の object が更新されずタイムアウトした。該当ソースを再コンパイルしてリンクしたログを確認した後の単独実行は成功した。

~~~text
bash outbox_transfer_drain_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/switch-visit/bin/LifecycleReference/debug/LifecycleReference.dll switch-visit
Switch matched at LifecycleIntent: sealed journal, sidecar with exact signed handoff, signed Ready packet
cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j1
[13/16] Building CXX object zone/CMakeFiles/seamless_zone_progress_lifecycle.dir/src/outbox_transfer_drain.cpp.o
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter='*/DurableAdmissionConnection.RecheckAfterActiveFlush/16'
[  PASSED  ] 1 test.
~~~

### Unity のスキルカタログとの照合

Unity 6000.3.21f1 で正本を実行した入力バイト、受理結果、skill a の cooldown を tests/transfer_catalog_unity.tsv に収録した（SHA-256 9375505935DFFDA56590BC32C00475E03990C5427AACE482EE10EED75798AAEB）。通常と ASan/UBSan の両方で26入力が一致した。UTF-16/32 は BOM の両エンディアン、UTF-8 は BOM と不正なバイトを含む。重複した cooldown フィールドでは先の値が有効。文字列 "2.5" は 2500 ms、0.0011 秒は 2 ms になった。数値 ID のケースは受理と a の欠落までを比較しており、変換後の ID はこのベクタには含まれない。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=TransferCatalog.*
[  PASSED  ] 1 test.
cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j2
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=TransferCatalog.*
[  PASSED  ] 1 test.
~~~

### 敵撃破の2段階予約（担当11）

所有スレッドでダメージ適用前に PlacementOutboxRuntime::try_reserve_event を呼ぶ。戻り値の PlacementEventTicket は journal の容量、worker の slot、placement 世代に結び付く。致死なら try_commit_reserved、非致死なら try_cancel_reservation に同じ ticket を一度だけ渡す。所有スレッドの pump で受け取る PlacementCompletion に ticket、event_outcome、event がある。GatewayConnector.cs の TryReserveEnemyKilledAdmission と同じく、host は自分の runtime、killer、session、現在または停止時に保持した lifecycle を再照合する。成功の条件は同じ ticket、durable_enqueued、および保存済み EnemyKilled の user、epoch、placement、zone、enemy、空の transfer ID の一致。取消の完了は同じ ticket と reservation_canceled。受付拒否、失効、永続化後の fence は EntityHealth の再利用 fence を開かない。

停止要求を受けたら新規予約を閉じ、既存 ticket の commit / cancel とその完了を drain する。未使用の ticket は5秒で shutdown_faulted。C# の ZonePlacementOutboxRuntimeTests.cs の664、681、741、785行から始まる4ケースを正本で個別実行した。C++ 側で他 runtime・二重使用、cancel と lease 喪失、停止後の commit、5秒境界を検査した。停止完了後に journal を再度開くと、同じ EnemyKilled が同じ event ID、sequence 1 で1件だけ残った。worker の総 slot 数は C# の maxDataJobs + 2 * maxActivePlacements + 1 で決まる。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=LegacyRetirement.EventTicket*
[  PASSED  ] 4 tests.
dotnet /build/zone-persist-ref/fixtures/bin/LifecycleReference/debug/LifecycleReference.dll ZonePlacementOutboxRuntimeTests.ReservationTicketFencesShutdownAndPreFenceCommitPreservesSequence ZonePlacementOutboxRuntimeTests.ReservationTicketRejectsForeignAndDoubleUseAndReleasesWorkerSlotOnCancel ZonePlacementOutboxRuntimeTests.ShutdownGraceFaultsOnlyUncommittedReservationWithoutCancelingIt ZonePlacementOutboxRuntimeTests.CancelLeaseFailureFaultsTicketAndReleasesEveryReservationLedger
Original C# fixtures: 4 passed, 0 failed
~~~
同じ4件を共有ツリーの /build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=LegacyRetirement.EventTicket* で実行し、[ PASSED ] 4 tests を確認した。

### 復旧時の登録世代・claim と、保存済みイベントのある Active からの再起動

正本の ZoneLifecycleRecoveryTransportCoordinator.cs:1025–1031 は、送る Hello / Offer に authority レコード内の outbox を載せる。同時に ZoneLifecycleAuthorityRuntime.cs:1394–1411 は、その要求を受理する前に、要求作成時に退避した実 journal と現在の実 journal の一致を検査する。C++ が作った Active で event 1 が保存済み、authority の最終発行番号が0の時点から、C# と C++ の両方で Hello と Offer が0を返した。復旧先で DrainIntent を永続化した後に event 1 を送信できる。この組合せを正本に照合した初回は送信値に1を期待したため失敗し、チェックポイントを送る規則に合わせて修正した。

初回登録では11秒以上の残存期限を持つ同一 lease を再取得できる。後続の typed claim では、更新した lease の期限が保存済み要求の期限と同じか検査する。期限が変わった場合は、更新後の proof に対する ACK を受けてから claim を採用する。C++ の試験は PreClaimRebind と Located、同じ owner での再登録、Takeover、LocatedKnown、Checkpoint を通過し、退役済み peer と不正な前 claim の version を拒否した。C# の対応する4ケースも個別実行した。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=ColdRecovery.*
[  PASSED  ] 3 tests.
bash outbox_recovery_restart_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/binding/bin/LifecycleReference/debug/LifecycleReference.dll
C# resumed native Active: Hello and Offer reported checkpoint 0 while journal contained event 1
C# resumed native Draining generation 6
C# resumed native Confirmed generation 12
dotnet /build/zone-persist-ref/binding/bin/LifecycleReference/debug/LifecycleReference.dll ZoneLifecycleAuthorityRuntimeTests.PreClaimRebindAndLocatedAdoptOnlyAClaimPendingPlacement ZoneLifecycleAuthorityRuntimeTests.LocatedClaimAckAdoptsOnlyAClaimPendingPlacement ZoneLifecycleAuthorityRuntimeTests.KnownClaimRebindTakeoverCatchupAndCheckpointKeepExactPreviousEvidence ZoneLifecycleAuthorityRuntimeTests.LocatedKnownCatchupAndCheckpointKeepExactPreviousEvidence
Original C# fixtures: 4 passed, 0 failed, 0 Unity EditMode only
~~~
共有ツリーで cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j2 後、/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=ColdRecovery.* は [ PASSED ] 3 tests。

Unity 実測の追加15入力（tests/transfer_catalog_scalar_unity.tsv、SHA-256 10C1240B6AA9E71BF01E70040F2AEE59680762F725B1517CA9645EB9C19D2BCF）について、行ごとの検索キーと入力バイトを復元した。通常ビルドの TransferCatalog.* は2試験、計41入力で全件一致。整数7はキー "7"、true は "true" に一致する。文字列 "+2" と "2x" は2000 ms、"1e999" は1000 ms、" 2 " と "NaN" は0 ms。小数ID 7.5は "7.5" で検索すると欠落するため、変換後の正確なキーは追加測定を要する。追加実測で確定したキーは次節に記載。

### カタログの最終照合

tests/transfer_catalog_exact_unity.tsv は Unity 6000.3.21f1 の実行結果（SHA-256 DC9BDFB694D277E4236D995A4DCA147213F05F4BCC5553742826F6684CF0BC25）。参照プローブが生成された Entries を直接列挙して確かめた。小数 ID は小数点以下6桁の固定小数で、7.5 は "7.500000"、負のゼロは "-0.000000"。数値を文字列で渡した cooldown は小数の接頭部を読み、"1e2" は1000 ms、"2.5E+2" は2500 ms、"+-2" は0 ms。実測3組（26＋15＋23）の計64入力が通常ビルドで一致した。

~~~text
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test -j2
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=TransferCatalog.*
[ PASSED ] 3 tests.
~~~

配布元 backend/gateway/GatewayServer/skills.json を JSON として読んで全10件の ID が文字列、cooldownSeconds が5〜25秒の整数であることを確認した。極端に長い数値文字列、JSON の多重入れ子、検査した例以外の壊れた文字列符号化に対する Unity の挙動は未確認。上記配布ファイルにそうした値は含まれず、実際の運用ボリュームは調査対象外。

### C# と C++ のプロセスをまたぐ再送・破棄

outbox_recovery_restart_compare.sh に逆方向を追加した。正本の C# fixture が作った Active の journal に残る EnemyKilled を別プロセスの C++ が開き、同一の ZPEV バイト列と event ID を再送する。誤った hash、claim、peer を拒否して残し、正しい ACK を受けて seal する。C++ が書いた Draining から別の C# プロセスを起動し、C# で保存イベントを ACK、各 checkpoint を経て Confirmed まで進めた。さらに別の C++ プロセスがその journal と sidecar で再起動し、不正な RecoveryId と古い peer のときは3ファイルとも保持し、正しい RecoveryCompleted で破棄した。通常と ASan/UBSan で双方向成功。試験の ACK は受信 peer を模擬しており、実 Progress DB の処理件数は担当11の横断試験で確認する。

同じ区切りで RecoveryTransport の原版14ケースを実行。C++ では、登録前と空 scan、GUID の D/N 形式、別 lineage、欠けた journal、他 zone の無視を確認した。Gather の途中からの復旧では Active の早すぎる verdict、異なる permit、conflict を拒否し、3回の再送周期でも DrainIntent を維持した。正しい verdict で同じ permit を保持したまま ReleaseIntent、Released、Draining の順に1世代ずつ進み、重複 verdict は二重適用されなかった。

~~~text
bash outbox_recovery_restart_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/reverse/bin/LifecycleReference/debug/LifecycleReference.dll
C# resumed native Active: Hello and Offer reported checkpoint 0 while journal contained event 1
C# resumed native Draining generation 6
C# resumed native Confirmed generation 12
C# saved Active with one EnemyKilled
[ PASSED ] 1 test.
dotnet /build/zone-persist-ref/reverse/bin/LifecycleReference/debug/LifecycleReference.dll ZoneLifecycleRecoveryTransportCoordinatorTests
Original C# fixtures: 14 passed, 0 failed, 0 Unity EditMode only
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=TransferCatalog.*:ColdRecovery.Barrier*:ColdRecovery.GatherVerdict*
[ PASSED ] 5 tests.
bash outbox_recovery_restart_compare.sh /build/zone-persist/asan/zone/zone_progress_lifecycle_test /build/zone-persist-ref/reverse/bin/LifecycleReference/debug/LifecycleReference.dll
[ PASSED ] 1 test.
~~~

### Switch の LifecycleIntent からの再起動と入場の正本8ケース

C# の switch-visit が生成した journal、sidecar、署名済み Ready が C++ の出力とバイト単位で一致した。別の C++ プロセスが同じ C# の保存ファイルを開き、final sequence 1 と Switch を Hello、Offer と authority で照合した。RecordedClose と古い接続の通知を拒否し、RecordedSwitchHistorical を受理した。LifecycleRecorded、RetirementAccepted、ReceiptReady、Confirmed の各 ACK を照合し、保存した receipt の理由 Switch と retirement ID を確認した。最後の正しい Completed を受けてファイルを破棄した。実 DB とプロセス強制終了を組み合わせる試験は担当11が実施する。

入場では登録世代・登録ゾーンの照合を担当07が受け持つ。admission 単体の8ケースは Ready（GUID の D/N）、重複、期限切れ、取消時の容量、イベント経路の開通後の取消、署名前の Transfer、無効な join を扱う。

~~~text
dotnet /build/zone-persist-ref/reverse/bin/LifecycleReference/debug/LifecycleReference.dll ZoneOutboxAdmissionCoordinatorTests
Original C# fixtures: 8 passed, 0 failed, 0 Unity EditMode only
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=Original/AdmissionReference.*
[ PASSED ] 8 tests.
/build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter=Original/AdmissionReference.*
[ PASSED ] 8 tests.
bash outbox_transfer_drain_compare.sh <通常またはASan/UBSanのzone_progress_lifecycle_test> /build/zone-persist-ref/switch-visit/bin/LifecycleReference/debug/LifecycleReference.dll switch-visit
Switch matched at LifecycleIntent: sealed journal, sidecar with exact signed handoff, signed Ready packet
[ PASSED ] 1 test.
~~~


### 元テストを移植して確認した制御枠と連続 Transfer

ZoneOutboxEventSenderTests の12件を C++ の SenderReference に移植した。AckBusy は、先行する制御操作2件のうち1件が worker で実行中でも、所有スレッドが完了を回収するまでは3件目の ACK を受け付けないことを検査する。PlacementOutboxRuntime の enqueue は実行中と完了未回収の枠を含めて数える。枠が空くと sender は保持していた terminal を再処理し、journal の ACK が 0 から 1 に進む。

DiscoveryReference とそのデータ別のケースは原版15件を移植した。別ディレクトリの sidecar と journal、前世代、世代をまたぐ lineage、混在する診断、再解析ポイント、上限超過時の候補抑止まで検査した。GatherHandoff は16件。連続 Transfer は受信時の handoff と次の Switch の ID を別に生成し、前者の ID で保存した visit を ACK した。次の DrainIntent は sequence 0、Draining は 1、Ready の final は 1 になった。通常 Close でも Ready に元の Transfer の C2 が保存された。

~~~text
zone_progress_lifecycle_test --gtest_filter=SenderReference.*           12 passed
zone_progress_lifecycle_test --gtest_filter=*Discovery*                15 passed
zone_progress_lifecycle_test --gtest_filter=*/DurableAdmissionConnection.*/17:*/DurableAdmissionConnection.*/18:*/DurableAdmissionConnection.*/19
[ PASSED ] 3 tests.
dotnet LifecycleReference.dll ZoneOutboxEventSenderTests               12 passed
dotnet LifecycleReference.dll ZoneLifecycleRecoveryDiscoveryTests      15 passed
dotnet LifecycleReference.dll ZoneOutboxRuntimeHostLifecycleTests ZoneTransferSkillHandoffDirectTests
Original C# fixtures: 21 passed, 0 failed, 1 Unity EditMode only
~~~

host fixture のうち ActiveSessionLookupRejectsAmbiguityAndNeverLeaksMutableAuthority は EntityHealth の実型に対して public メンバーを照合する。コンソールはこの1件を明示的に除外している。上記件数は通常構成。最終の通常・ASan/UBSan 全体結果は別途集計する。

Unity 6000.3.21f1 の EditMode で host 原版17/17が成功（failed 0、skipped 0、9.14秒）。結果 XML `P:\Temp\cstocpp-zone-records\editmode-host-lifecycle\run1.xml` の17件を確認し、実型の reflection を使う ActiveSessionLookupRejectsAmbiguityAndNeverLeaksMutableAuthority も Passed。


host に接続した admission が単独で storage の完了を回収する経路を閉じた。OutboxRuntimeHost::active_lifecycle_by_session は一意なセッションの C2 を値で返し、停止後は空になる。HostReference 11件と HostFlush 6件が通常構成で通過。後者は実ファイルの commit footer を fsync した直後に止め、CommitIntent と Active の両方で旧 peer の失効、正しい peer への rebind、書き込み後の例外を検査する。C++ の17件は各原版の実行時の操作列に対応する。CLR メンバー可視性の assertion は Unity の原版で確認した。

Switch の逆方向も確認した。C++ が保存した LifecycleIntent（final sequence 1）を別の C# プロセスで開き、別 peer と RecordedClose を拒否、RecordedSwitchHistorical の受理後に4世代の checkpoint を確認。Confirmed に誤った retirement ID を渡すと保持し、正しい Completed の後にファイルが消えた。同じコマンドで C# の保存ファイルを別の C++ プロセスが処理した。

~~~text
zone_progress_lifecycle_test --gtest_filter=HostReference.*:Original/HostFlush.*
[ PASSED ] 17 tests.
bash outbox_transfer_drain_compare.sh /build/zone-persist/close-build/zone/zone_progress_lifecycle_test /build/zone-persist-ref/switch-visit/bin/LifecycleReference/debug/LifecycleReference.dll switch-visit /build/zone-persist-ref/host-port/bin/LifecycleReference/debug/LifecycleReference.dll
C# recovered native Switch at sequence 1 and removed files after exact Completed
[ PASSED ] 1 test.
~~~

### 回復証拠の再取得と旧 authority 無しの退役

通常ビルドで次を実行した。GatherHandoff の新規4件と SenderReference の2件が成功。cold recovery の単独試験は、照会例外、identity の epoch 違い、token 違い、期限が同値、期限が延びても残り11秒未満の順に失敗を注入した。各回で5秒の再試行まで送信を保留し、有効な証拠で同じ bootstrap attempt のまま revision が1回だけ増えた。根拠は ZoneLifecycleAuthorityRuntime.TryRefreshRecoveryProof と ZonePlacementOutboxRuntime.RefreshRecoveryProofWorker。

実行ファイルは /build/zone-persist/close-build/zone/zone_progress_lifecycle_test。以下はフィルターと出力の末尾。

    --gtest_filter=GatherHandoff.RecoveryOfferCoalesces*:GatherHandoff.RecoveryProofFailure*:GatherHandoff.ExpiredOfferCannot*:GatherHandoff.ClaimedProofExpiry*:SenderReference.FencingChange*:SenderReference.TransientProof*
    [  PASSED  ] 6 tests.
    --gtest_filter=ColdRecovery.RejectedRefresh*
    [  PASSED  ] 1 test.
    --gtest_filter=LegacyRetirement.*-LegacyRetirement.EventTicket*
    [  PASSED  ] 11 tests.

ZoneSourceRetirementCoordinatorTests の定義順で、1は OriginalSwitchDiagnosticVector、2は CloseRetainsAppliedUntilExactCurrentReceipt、3は RejectsWrongReasonPeerTupleAndConflictingRetirement、4は PhysicalDisposeFailureRetainsAdmissionAndEmitsNoReceipt、5は PendingEventBlocksRetirementAndGatherWithoutAuthority、6と14は PendingReceiptChargesCapacityAndConfirmedEvictionAllowsNewConsumer、8・9・10は ExactSwitchRetiresOnceAndReplaysUntilEviction、11は CleanupFailuresRetainRegistryAndRecoverWithoutNewPhysicalRetirement、16は DisposeNeverConfirmsOutstandingPhysicalRetire で検証した。7は以下の所有者スレッド契約の競合試験に対応し、12・13・15は移植件数に含めていない。

### 契約の違い（本番の呼び出しスレッド）

C# のサーバースクリプトと Unity 側の呼び出し箇所を調べた範囲では、以下の2つの入口へ worker スレッドから到達する本番経路は見つからなかった。

- 退役要求は Server.Update（Server.cs:169,176）から NetworkManagerBase.Update の PollEvents（NetworkManagerBase.cs:82–84）を呼び、同:53–64 の listener がパケットを復号する。GatewayConnector.cs:971 で登録した OnZoneSourceRetire2（同:1675）が同:1704 の SourceRetirement.TryRequest を呼ぶ。
- ZoneVisited は GatewayConnector.cs:950 で登録した TransferCommit 受信（同:1450）、または FixedUpdate（同:816,819）から DrainRemoteOutboxAdmission（同:2241,2346）を経る。ActivatePreparedRemoteTransferAsync（同:2681）は Unity メインスレッドで開始し、同:2695 の Task を await して同:2741 で TrySubmitEvent を呼ぶ。この await は Unity の同期コンテキストを引き継ぐ。
- EnemyKilled は EnemyBase.cs:255,608–614 が EntityHealth の同期的な DamageAdmission を接続する。EntityHealth.ApplyDamage（EntityHealth.cs:110,124）は combat Update（ServerCombatSystem.cs:66,489,502、ServerSkillCombatSystem.cs:53,271,320）、ProjectileMovement.Update（ProjectileMovement.cs:120,176）、AI の攻撃やネットワークイベント処理から呼ばれる。GatewayConnector.cs:4211 で予約し、EntityHealth.cs:149,151,169 が致死・非致死等に応じて同一呼び出し上で commit/cancel を選ぶ。実際の enqueue は GatewayConnector.cs:4219,4233。worker がディスクを処理し、完了は同:2252 の host.DrainCompletions に戻る。

C# の原版試験は任意スレッドから直接呼び、予約途中で別スレッドが同期的に待つことまで検査する。C++ は認証 capability と placement を所有者スレッドで扱う。試験用キューへ barrier で同時に到着する10件の退役と2件のイベントを投入し、所有者が順に処理した。退役の lease 解放と local leave は各1回、残り1枠へのイベント予約・enqueue は1件だけ成功し、再オープンした journal も対応するイベント1件・sequence 1だった。

    /build/zone-persist/close-build/zone/zone_progress_lifecycle_test --gtest_filter=LegacyRetirement.Competing*
    [  PASSED  ] 2 tests.

### 第2段の原版照合の追加記録

リンクする13 fixture のうち、参照 runner が Unity EditMode 専用とするケースは2件。host の ActiveSessionLookupRejectsAmbiguityAndNeverLeaksMutableAuthority と transfer drain の TrustedReauthenticationCannotClaimRetainedReadyAndCooldownDeadlinesNeverShorten は、既出の Unity 6000.3.21f1 の結果でそれぞれ成功した。現時点で追試を要する Unity 専用ケースは0件。

複数 placement による Gather の回復再試行では、正本 fixture は journal ごとの容量1024 bytes、runtime 全体4096 bytes、data jobs 2を使う。PlacementOutboxRuntime::DataLimits でこれを指定できる。未指定時は本番 GatewayConnector と同じ active placements と journal の payload bytes を使用する。2巡4回の worker 開始順、両 permit への offer、両方の release を照合した。ReleaseIntent の完了時に peer を失った場合は、sidecar の確定済み phase と owner がまだ消費していない completion の phase を照合して同一 consumer だけが引き継ぐ。worker slot が失効した permit は予約件数とバイトを返し、placement のファイルを閉じる。物理退役そのものが失敗した場合は obligation を保持する。

通常ビルドの /build/zone-persist/close-build/zone/zone_progress_lifecycle_test で、Close の LifecycleRecorded / RetirementAccepted / ReceiptReady / Confirmed の4段階について、第1・第3 flush の双方で障害を注入した。確定前の receipt / applied は送れず、失敗時は obligation が1件残り、ReceiptReady 確定済みの場合のみ同じ receipt を再送できた。

    --gtest_filter=*/CloseRetirementBoundary.*:NormalCloseReference.LeaseLossAt*:NormalCloseReference.UnexpectedWorkerFatal*
    [  PASSED  ] 10 tests.
    --gtest_filter=LegacyRetirement.AcceptedRetirement*:LegacyRetirement.NormalCloseRefuses*:LegacyRetirement.WorkerFatalAfter*:LegacyRetirement.ConfirmedEviction*
    [  PASSED  ] 4 tests.

### lnl 切り替え後の作業コピーでの検証

zone_progress_lifecycle_test を新しい lnl::NetPeer とリンクした。回復のテストは同じ fixture manager の handle を再利用する。Original/SavedDrainIntent は2/2。保存済み DrainIntent の retirement ID を保持し、journal が空なら最終 sequence 0、未 ACK の EnemyKilled がある場合は同じ ZPEV を再送し、正しい terminal ACK 後に最終 sequence 1 で seal する。どちらも Confirmed のコピーから再起動し、現在の接続の exact Completed だけが残りの3ファイルを削除した。

WorkerStopsBeforeIo は6/6、LegacyRetirement.ExternalStop は1/1、OpenFence は2/2、PermitGrace は2/2。worker が受理後に停止しても Open、Commit、Read、Ack、Seal、Close は所有者へ1回だけ失敗を届ける。open 完了直前の lease 喪失では worker がファイルと lease を閉じるまで容量を保持する。release が既に受理された permit は停止要求から5秒経っても処理を完了し、未使用だけがその時点で失効する。

BootstrapRestart は4/4、RecoveryWorkerFence は4/4、ColdRecovery.PreparationWithoutPeer は1/1。lease または peer が worker 実行前に置換された場合、ID と sidecar は変化せず、同じ試行の正しい証拠で再開する。DirectHandoff は3/3。容量1で6回の訪問、異なる gateway・fence・placement と cooldown の拒否を確認した。最終サニタイザと正本対応表の残りは作業中。

新 lnl と seamless-zone のリンク後、Original/RecoveryRefreshStage は5/5。Prepared、ClaimPending、Claimed、CheckpointPending、CheckpointApplied の各地点で、proof revision と期限だけを更新し、sidecar の2スロットと journal 全体が変更されないことを確認した。

### 第2段の元テスト対応と再起動の最終照合

番号は unity/Assets/Tests/EditMode/ の各 fixture の宣言順で、各 TestCase を1件とする。複数の元テストの連続した操作を1個の C++ テストで検査する場合がある。対象は13 fixture、計281ケース。Unity 固有の EntityHealth の reflection と GatewayConnector の cooldown の2ケースは別に実行された EditMode の結果（host 17/17、transfer 18/18）を使った。C++ の cooldown 境界は担当11が送信から実 UDP の受信まで確認した。

| 元 fixture と番号 | C++ の対応箇所 |
|---|---|
| PlacementRuntime 1–8 | LegacyRetirement.ShutdownQueuesAcceptedEvents、UndeliveredCommit、JournalControl、OpenFence、OpenRejectsUnknownMode、CompletionHoldsDataAndControlCapacity。所有スレッドからの受付、callback 中の容量、FIFO、shutdown ready の順序。 |
| PlacementRuntime 9–19 | PersistenceWorkerTest の round robin / fatal、ZoneDurableOutboxTest.PostFlushFenceRetainsExactBytes、JournalControl の4ケース、SharedWorkerKeepsOtherOwnersCallbacks、ThrowingCallback、ShutdownQueuesAcceptedEvents。authority 検査は worker 上で5秒、送信用 proof は11秒。 |
| PlacementRuntime 20–29 | AtomicAdmission の4ケース、CompetingEventCommands、ShutdownQueuesAcceptedEvents、OpenFence、PersistedButFencedCommit、ExternalStopFaultsReservedTicket。所有者 queue への同時投入は本文「契約の違い」を参照。 |
| PlacementRuntime 30–38 | WorkerStopsBeforeIo の Open、Commit、Read、Ack、Seal、Close、ShutdownQueuesAcceptedEvents、UndeliveredCommit、TwoThousandSubmitDrainCycles。 |
| PlacementRuntime 39–48 | EventTicketCommitsAfterShutdown、EventTicketRejectsForeignAndDoubleUse、PermitGrace の2ケース、EventTicketShutdownGraceExpires、QueuedCancelCompletesAfterShutdownGrace、ExternalStopFaultsReservedTicket、EventTicketFencedCancel、ReservedDataDoesNotStarveControl、FatalWithUnusedReservation。 |
| AuthorityRuntime 1–12 | AuthorizedOpenBoundary の3境界、admission / OpenFence による通常と legacy の open、RejectedDatabaseOpen、DatabaseCheckpointSlot、NeverOpenedProof、SealPersistedAfterDrainIntent。 |
| AuthorityRuntime 13–27 | ColdOpenBindsExactProof、PreparationWithoutPeer、RecoveryWorkerFence、BootstrapRestart、ConfirmedBootstrap、RecoveryStorageMutation。送信コピーの改変、異なる digest、以前の peer、交換前の revision、別 runtime の handle、物理削除完了前の閉じた handle を検査。 |
| AuthorityRuntime 28–35 | InitialEntryAdoptsRenewal、ColdOpenBindsExactProof の PreClaimRebind / Located / SameOwnerRebind / Takeover / LocatedKnown、DatabaseCheckpointSlot の exact ACK、RecoveryWorkerFence の claim 中の peer / lease 交換、AuthorityOriginal の C2 全フィールド、OwnerBindingOfferAndClaim の UTF-8 上限。 |
| AuthorityRuntime 36–49 | BootstrapRestart の4境界、RecoveryRefreshStage の5状態、ClaimRefreshFailure の5種。 |
| AuthorityRuntime 50–58 | ExpiredFrozenClaimNeedsWorkerRefresh、ClaimedTransitionSupersedesPendingOffer、RecoveryWorkerFence、MissingJournalOrInvalidRecoveryLease、ConfirmedBootstrap の2ケース、MetadataOwnership の2ケース。 |
| TransferDrain 1–5 | DurableAdmissionConnection の packet serializer 往復、TransferOriginal の Ready の所有、証拠の改変・競合、各 phase の durable flush。 |
| TransferDrain 6–14 | DurableAdmissionConnection の Switch/Abort、TransferOriginal の書込み失敗・容量・Gather 先行2件・Ready 所有者。#14 後半は担当11の GatewayAdmission.SignedHandoffReplayUsesFirstImportAndRejectsOtherPeer と UDP 境界 1499/1500。 |
| TransferDrain 15–18 | DurableAdmissionConnection の連続 Switch、sequence 1 後の Switch と通常 Close、Applied 再送と exact signed receipt。 |
| RecoveryTransport 1–8 | BarrierRequiresRealLineage、PreparationWithoutPeer、ColdOpenBindsExactProof、InitialEntryAdoptsRenewal、RejectedRefresh。 |
| RecoveryTransport 9–14 | SavedDrainIntent の pending 有無、resume_confirmed、ReplaysOldestSavedBytes、GatherVerdict、ClaimedActiveWithoutEventsWaitsForExactGatewayClose。 |

C++ の recovery request は値で返す。RecoveryHandle は runtime と placement 世代で検証し、peer の交換時に送信可能な request と古い capability を失効させる。C# 内部の draft の ReferenceEquals に対応する試験では、同じ bytes / digest のリプレイ、呼び出し側のコピーの改変、失効した peer と revision の拒否を確認する。lease の期限は UTC Unix milliseconds で、C# の DateTimeKind.Local は型に含まれない。空の holder・request、異なる identity、無効な期限は bootstrap で拒否する。

outbox_recovery_restart_compare.sh は C++ → C# と C# → C++ の両方向で Active、DrainIntent、Draining、DrainReady、LifecycleIntent、LifecycleRecorded、RetirementAccepted、ReceiptReady、Confirmed の9地点を通した。参照 fixture は ACK を待つ durable 境界で試験用ファイルを /bin/cp で複製する。元の recovery ID、未 ACK の保存 bytes、seal の最終 sequence、現在の checkpoint を照合する。Confirmed の削除には現在の接続の exact Completed が必要。Switch の LifecycleIntent は switch-visit で両方向を検査する。

担当11は起動時に lease を取得してからロックを確保し、discovery の barrier が開くまで remote join を拒否する。所有者スレッドが毎フレーム OutboxRuntimeHost::drain_completions() を呼ぶ。停止は admission.dispose()、Gateway の pending の中止、host.request_shutdown() の順で、shutdown_completed() まで同じ drain を続ける。PlacementOutboxRuntime::stopped() は所有者に完了を届けた後に成立する。担当07は現在の capability を ingress に渡し、切断時に失効させる。担当08は claim_local_retirement の requires_local_leave が真のときだけ実体と可視集合を退役させ、同じ claim に complete_local_retirement または abort_local_retirement を返す。戦闘を接続する担当11は damage 前に try_reserve_event、死亡なら try_commit_reserved、非致死・中止なら try_cancel_reservation に同じ ticket を渡す。persisted_but_fenced では保存した event ID / bytes を保持し、再送と重複排除で整合を取る。

### 最終実行コマンド

PowerShell から開発コンテナに入り、通常、ASan/UBSan の順で実行した。/build/zone-persist/final-verify.sh はこの実行のコマンド列で、各コマンドの標準出力と標準エラーを final-normal/ と final-asan/ に保持する。以下の b は通常で /build/zone-persist/close-build、ASan/UBSan で /build/zone-persist/asan。

    ./server-cpp/tools/dev.ps1 bash -ec 'bash /build/zone-persist/final-verify.sh normal && bash /build/zone-persist/final-verify.sh asan'
    cmake --build "$b" -j2 --target zone_progress_lifecycle_test zone_gateway_session_test zone_discovery_compare zone_persistence_test outbox_journal_files_test outbox_journal_peer authority_sidecar_peer guardian_outbox_peer
    "$b/zone/zone_progress_lifecycle_test"
    "$b/zone/zone_gateway_session_test" --gtest_filter=PreparedImport.*
    "$b/zone/zone_persistence_test"
    "$b/zone/outbox_journal_files_test"

参照用の通常実行は次のコマンド。比較スクリプトの実引数は上記 final-verify.sh にあり、代表例を示す。

    n=(/src/unity/Library/PackageCache/com.unity.ext.nunit*/net40/unity-custom/nunit.framework.dll)
    lib=(/src/.nuget/packages/seamless.litenetlib.bounded/*/lib/net8.0/LiteNetLib.dll)
    dotnet build /build/zone-persist/close-stage/zone/tests/reference/LifecycleReference.csproj -p:RunOriginalFixtures=true -p:UnityAssets=/src/unity/Assets -p:NunitFrameworkPath="${n[0]}" -p:LiteNetLibPath="${lib[0]}" --artifacts-path /build/zone-persist-ref/final-fixtures --disable-build-servers -m:1
    ref=/src/server-cpp/zone/tests/reference
    fixture=/build/zone-persist-ref/final-fixtures/bin/LifecycleReference/debug/LifecycleReference.dll
    dotnet "$fixture"
    bash "$ref/outbox_recovery_restart_compare.sh" "$b/zone/zone_progress_lifecycle_test" "$fixture"
    bash "$ref/outbox_transfer_drain_compare.sh" "$b/zone/zone_progress_lifecycle_test" /build/zone-persist-ref/final-trace/bin/LifecycleReference/debug/LifecycleReference.dll switch-visit "$fixture"

通常版の出力末尾は lifecycle 262 passed、prepared 1 passed、persistence 26 passed、files 3 passed。通常の照合は admission／Gather／Close の3組、discovery の15入力と再起動3地点、通常退役、退役の42カウンタ、Switch 2経路、BootstrapHello と双方向の再起動すべてが成功した。第1段の journal 比較では 844 bytes の一致、12 process-exit、12 syscall 注入、3 repair 境界、16 torn と16改変、認証済み連番飛び1、追加の違反8種を確認。sidecar は 29130 bytes、12 write/fsync 境界、footer/header 破損4、認証済み長さ・世代の違反2。Guardian の2組は528 bytes と882 bytes。

    Original C# fixtures: 275 passed, 4 failed, 2 Unity EditMode only

失敗は ZoneGatherPermitRegistryTests.cs の176、442、671、717行で、以前に記録した同期点の差を再現した。歴史的な 236/241 は当時の対象範囲での結果。上の281件が現在の全対象。C# のテストと本番コードは無変更。C++ では durable 完了と所有者の outbound を別々に待ち、その間の再入・順序と元の後続 assertion を調べた。shutdown-refresh は所有者の pump で停止結果を受け取る。admission の durable phase の試験用観測は本番の control permit を占有せず、同じ placement の FIFO の直前の書込みを待つ。Gather の worker-stop は C# と同じく worker そのものを停止する。

最終の ASan/UBSan でも同じ292件と全比較が通った。clang-format 後の通常版で見つかった試験用 control permit の競合、停止の pump、ASan が再現した2件の試験内の先行 submit の完了待ちを修正した。永続化中に TryReserve が即時拒否できるのは C# の Monitor.TryEnter と同じであり、原版の ThrowingCallback と同様、所有者に完了を届けてから次を投入する。変更後の通常版 lifecycle 262件を再確認した。最終の増分コンパイル警告は通常と ASan とも0件。以前の transfer_control.cpp の GCC 警告2件は担当11が修正・再ビルド済み。担当09の試験が起動したコンテナはいずれも終了した。

    [==========] 262 tests from 47 test suites ran. (4359 ms total)
    [  PASSED  ] 262 tests.
    [==========] 262 tests from 47 test suites ran. (7061 ms total)
    [  PASSED  ] 262 tests.
    C# recovered native Switch at sequence 1 and removed files after exact Completed
    C++ resumed C# ReceiptReady through exact Completed
    PASS normal
    PASS asan

    ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1 /build/zone-persist/asan/zone/zone_progress_lifecycle_test --gtest_filter='*/DurableAdmissionConnection.*/3:*/DurableAdmissionConnection.*/10:LegacyRetirement.ThrowingCallback*:LegacyRetirement.NormalCloseRefuses*' --gtest_repeat=5
    [==========] 4 tests from 2 test suites ran. (49 ms total)
    [  PASSED  ] 4 tests.

5周すべて成功（20/20）。全体の292件にはこの反復を加算していない。復旧 fixture は Gateway と Progress の応答を試験側で生成する。実 DB・ホストの強制再起動を含むサービス横断の実行、および UDP の実接続の証拠は担当11の記録に属する。


## 独立レビュー指摘36　保存失敗後の進行イベント再送

`/build/review-zone/report.md:302–304` と `sender-fault/observed.log` に記録された事象を、通常 sender の部品試験で再現した。初回送信後、同じ placement の保存ジョブに例外を注入し、失敗完了を受けて時計を5秒進める。保持した proof の残り時間は6秒で、更新を経ずに再送できる条件だった。修正前の `SenderReference.StorageFailureSuppressesRetryWithUnexpiredProof` は `sent.size() == 2` で失敗し、修正後は累計1回になった。計測したのは sender の送信呼び出し回数で、Gateway の適用回数は測定していない。

正本の `ZoneOutboxEventSender.cs:139–151` は毎回の選択時に `GetState` を呼び、Active・SealRequested・Draining だけを進める。`ZonePlacementOutboxRuntime.cs:335,1938,1995,2008` が未登録、最終 ACK、seal、保存例外の各状態を定める。C++ の `OutboxEventSender::pump` は、各 flight の read・ACK・proof 更新・送信の前に `PlacementOutboxRuntime::can_pump_event_sender` を呼ぶ。保存 worker が立てた failed フラグは cleanup 完了前から効く。通常の journal が open の間と、seal 後に未 ACK のイベントがある間は処理できる。`SenderReference.SealedPlacementRetriesOnlyUntilTheLastEventIsAcknowledged` は seal 後に同じバイト列・attempt で再送され、最後の ACK 後には次の再送時刻が来ても送信回数が増えないことを確認する。

| 追加点検した送信経路 | 再送時の状態照合 |
|---|---|
| Recovery claim / checkpoint | `outbox_recovery_transport.cpp:317–390` の drive は、保存済みの ClaimOffer / CheckpointRequest を再投入する場合も recovery_checkpoint と recovery_journal を取り直す。`placement_outbox_runtime.cpp:318–330,956` で handle の所有者・世代・release 状態、failed フラグ、authority の有効性を検査する。 |
| Recovered event | 同じ drive の検査を通って progress に入り、journal を再取得してから event offer を投入する（`outbox_recovery_transport.cpp:365–367,781–788,972`）。既にキューに入れたパケットを取り出す段階では両版とも現在の peer を照合する（C# `ZoneLifecycleRecoveryTransportCoordinator.cs:221,378–385`、C++ `outbox_recovery_transport.cpp:227`）。 |
| Gather release receipt | `outbox_gather_permit.cpp:251–278,303–326` の dequeue と送信可否検査は Released を再照合する。tombstone から再送する場合も authority を検査する。authority は runtime.current を経て failed を棄却する（同ファイル55行、C# `ZoneGatherPermitRegistry.cs:475–498`）。 |

上の4経路はソース上の点検で同型の漏れは見つからなかった。今回の故障注入を追加した対象は通常 sender である。

開発コンテナでの実行結果（通常版の本体もリンク済み）。

```sh
cmake --build /build/zone-persist/close-build --target zone_progress_lifecycle_test seamless-zone -j2
/build/zone-persist/close-build/zone/zone_progress_lifecycle_test
# [==========] 264 tests from 47 test suites ran. (3998 ms total)
# [  PASSED  ] 264 tests.

cmake --build /build/zone-persist/asan --target zone_progress_lifecycle_test -j2
ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1 /build/zone-persist/asan/zone/zone_progress_lifecycle_test
# [==========] 264 tests from 47 test suites ran. (6938 ms total)
# [  PASSED  ] 264 tests.
```

ログは `/build/zone-persist/36-{green,asan}.log`。通常版の作業写しの本体リンク時に、対象外の `transfer_control.cpp` から GCC の警告が2件出た。
