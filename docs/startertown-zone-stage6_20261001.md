# StarterTown 第6段階 — 実ノート負荷・障害試験

2026-10-01。ユーザー合意の初回負荷は **8接続・30分**。性能上限、長期運用保証、遅延・復旧SLOの合意とは区別する。第4段階の正確性試験は受入済みで再利用する。ノート常駐配備と、旧bundle59B5でログイン前の1回の実OS再起動・8プロセス復帰を確認済み。現在のbundle654/backend117では、通常起動と8プロセスreadyを確認したが、ログイン前のOS再起動は未確認。保存・隔離復元・本番運用全般の受入は未完了。

## 現在の実機接続

ChromeリモートデスクトップのNOTE-SERVERへ接続成功。画面でWindowsのWi-Fi IPv4を確認してMAINから標準22番ポートへSSHを試したが5秒でタイムアウト。登録名NOTE-SERVERはMAINで名前解決できない。タイムアウトだけでOpenSSH未導入、ファイアウォール原因、認証不可のいずれかに断定しない。MAIN既存SSH設定に対象と識別できるエントリはない。認証・鍵内容は未読取。

その後ユーザーがOpenSSH起動とMAIN限定の受信許可、ホスト鍵指紋の一致確認、MAIN専用公開鍵の登録を実施。MAINからStrictHostKeyChecking=yes、専用鍵でNOTE-SERVERへのSSH認証とhostnameを確認できた。初期timeout記録は履歴として保持する。Computer Use guidance.mdのterminal自動操作・Windows security settings変更禁止に従い、リモート画面からSSH導入・接続許可設定は行っていない。ホスト鍵検証を無効化して接続成功にしていない。

## 実施順序

| 工程 | 実行・観測 | 判定 |
|---|---|---|
| 前提 | ノート実inventory、固定build15・現在backend117（旧cold証跡はbackend118）/catalog対応hash、四Zone ID21–24、TLS、永続DB/Redis/Auth/outbox、正常停止・再起動・隔離復元を第5段階で確認 | ノート上の証跡が揃うまで本番相当の合格判定をしない |
| 試験器 | MAINから正規Gatewayへ接続する限定adapter、Remote Canonicalのepoch/sequence/revision/pending/terminal契約、四Zone計測を接続 | LegacyProof/SQLiteやproxy Zoneの結果へ置換しない。実移動・正規保存が到達するfocused確認を先に行う |
| 通常負荷 | 8同時接続を30分観測。接続・ウォームアップ・最終flushを観測時間と別記。四Zoneへの分布、移動・隣接辺転送・採取/戦闘/保存の操作数を開始前に固定 | 実接続数、各Zoneのauthority操作処理数、保存terminalを確認。送信数だけで負荷成立にしない |
| Zone障害 | 通常負荷と別窓で試験専用の一Zoneだけ停止・同じ成果物で再起動。owned PID/開始時刻/build/Zone IDを照合して操作 | 旧所有者の退役、stale操作拒否、復旧後の現ownerと座標、再ログイン・保存一致。異なる四Zoneに同名代替があるとは仮定しない |
| DB断 | 専用試験DBへの接続断・復旧を独立窓で実施。製品pendingの未確定状態と同key再送を追跡 | 無応答を成功にしない。復旧後exact replayと一回だけのcommit/報酬、revision、永続読戻しを確認 |
| 最終照合 | 新SID再ログインsnapshotとDB、操作記録・死亡・報酬を対応。試験器と四Zone/backend/DBの時系列を照合 | 死亡時操作拒否、座標誤差・範囲・所有権・重複報酬の条件を緩めない。死亡を発生させた場合は実クライアント記録を突合する |
| レビュー | 生データ、hash、実ホスト、操作条件、欠測、失敗、復旧、cleanupを独立レビュー | 数値・正確性・復旧の受入条件を満たした場合だけ第6段階完了 |

8接続の配置案は四Zoneへ各2接続、負荷生成はMAIN、四Dedicatedとbackend/DBはノート。これは測定器と描画の負荷を分ける案であり未実行。実描画クライアントによる確認とBot負荷の証拠を区別する。操作頻度・遅延閾値・復旧時間の採用基準は測定前に提示する。過去LoadTestの暫定SLOを自動継承しない。

## 計測と欠測の扱い

- 四ZoneをID・PID・generation・build付きで個別収集。CPU、private bytes、working set、OS空きRAM、GC、tick/frame間隔、active player/NPC、ネットワーク、ディスク、入手できる熱・電源情報を記録。採れない温度は未計測とする。
- Gatewayのloop・transfer・recoveryと操作ごとの実結果、ProgressのHTTP/terminal到達時間、PostgreSQLへの永続commitと読戻しを対応させる。Npgsql SQL時間と操作のdurable ack時間を区別する。
- histogramsの分位はbucket近似、Zone last/max/累計は全frameのp95/p99ではない。欠測やsample数0、再起動counter resetは成功/ゼロに変換しない。
- Gatewayのremote pending save gaugeは常時0の実装であり、SQLite commit時間とともにCanonical保存健全性の合格根拠に使わない。
- ノートOSと基盤を含めてメモリを計測する。8接続30分の成功から最大CCUや24時間稼働を保証しない。

## 既存ツールの判断

`outputs/startertown-zone-stage6-20261001/load-tool-gap-review.md/json`を根拠とする。既存LoadTestはLegacyProof/SQLite・Zone_Default前提、ExternalZonesはbackend切替ではなく実転送シナリオにも対応していない。HeavyStateは正規Canonical commandにならず送信数だけではcommit証拠にならない。単一Zone metricsの欠測時に合格し得る箇所もある。

`backend/gateway/LoadTest/run-with-real-zone.ps1`は単一HauntedVillage/ID1、秘密のstdout、全ZoneServer強制停止、CPU affinity/priority変更を含むため常駐ノートに実行しない。既存のスケジューラ・統計・移動入力等の再利用部分と、限定adapter・四endpoint collector・実障害制御を分離する。Stage4ランナーも使い捨てDB/RedisのE2E起動であり、常駐配備の代わりにしない。

障害操作は隔離した試験用永続データだけに限定し、稼働中の無関係プロセス、コンテナ、保存先を変更しない。所有確認不能なら障害注入を中止する。第7段階の一般公開は今回の対象外。

2026-10-02 13:13 JST時点：ノート常駐配備、負荷adapterと各検証用計測器の実装・静的レビューは完了。ユーザーが負荷用キーのMAIN一時転送を明示許可し、SSHから試験プロセス環境へのメモリ内転送を実施した。実DiscoveryはHTTP/1 gRPC-Webと32文字のテストアカウントで認証・4件のAccepted/ACKまで到達したが、通常モードの制御packet受信が未対応で失敗。元のDiscoveryとcleanupは不合格を保持する。正常停止（強制なし・永続領域保持）後にDB配置Closed4/root4を確認し、通常再起動で8プロセスready/TLS/4登録/世代8、4Zoneプレイヤー0を別途観測した。現在はadapterの限定修正・独立レビュー中。focused保存/DB照合、実8接続30分、障害・隔離復元・rollbackは未実施で第6段階未完了。証拠は outputs/startertown-zone-stage6-20261001/current-status.json および各discovery-v2記録を参照する。


2026-10-02 13:46 JST更新：接続adapter v4と稼働検証器D373を独立レビュー後に実行し、4ZoneでAccepted/ACK、生存HP100、同じbindingのowner frame、対応シーンを確認した。切断後のZoneプレイヤー0が60秒内に成立せず、Discovery全体とcleanupは不合格。Gatewayのnormal replacement用旧所有権保持・lease継続がsource上の原因として独立レビューで指摘された。正式なdurable Close/receiptを使う通常切断の退役設計中で、保存・所有権を緩めて測定は進めない。現在ノートのサーバーは正常停止済み（forcefalse、永続領域保持、saveunverified）。focused保存/DB照合、実8接続30分、障害試験は未実施。

2026-10-02 16:00 JST更新：Gateway通常切断の正式Close/receipt退役をレビュー・配備（bundle654/backend117）。新配備は8 ownedプロセスready。Discovery4接続はfresh native前後照合、同一4ゾーン所有権、cleanup0で全体成功。Focused8接続は30.0088秒・最小8ownerを維持し、各初回SetCharacterClass epoch1/seq1/rev0→1 RecordedOkを確認したが、全8のseq2がpendingのまま最終drain25秒で不合格。readonly NOTE PostgreSQLは32roots/32Closed/8normalCommands/reward0、保存8件のclass1/rev1/epoch1を照合。30分負荷・focused再ログイン・障害/隔離復元/rollback・新bundleのログイン前OS再起動は未合格。旧cold proofは旧bundleの限定履歴。キーは許可されたMAIN一時メモリ→子環境の方式のみ。

2026-10-02 17:00 JST：test adapter v5.1（DLL063459/12manifestB08E/source32 7EF48、164self/4wirefixture）とlauncher8B03が独立approve。実Focused8×30.0058秒/minimum8owner、canonical SetCharacterClass保存24件（各epoch1 seq1–3/rev1–3）、8newSID/binding再ログイン/class1rev3/pending0、4zone最終0を確認。readonly NOTE DB24ledger全キー/operation/outcome/revision、8rootclass/revision/currentcommandepoch1とsession_epoch2、全履歴配置Closed+final_event非null・現session配置1件が一致。初回のhistory join重複によるRoot照合失敗は保存し、DB更新なしで正しい集約照合に修正。独立Focused局所approve。8×1800秒の実負荷は16:49:33開始し、17:00現在進行中。baseline操作は移動10Hz、save/gather/combat/境界転送各0で、直前Focused保存と第4段階のゲーム正確性証拠を分ける。NOTE16ownedプロセスのresource2100秒観測は16:48:10開始、最初sample有効後に負荷起動。まだbaseline完了/性能SLO/Stage6全体/本番合格ではない。

## 2026-10-02 17:37 JST：実8接続・30分試験の終了結果

負荷試験用キーはユーザーの許可に基づきSSHからMAINの起動プロセスのメモリへ読み、子プロセス環境へ一時注入した。秘密値をファイル・引数・ログへ保存していない。

`load-v5-1-1790927271683-run/report.json` は純観測1800.0032968秒・最小所有接続8を完了した。ただし、正常切断後の4ゾーン0人確認を経て、新しいAuthログインは成功したものの、Gatewayで8人全員がSessionRejectedとなった。再ログイン時の新SID・所有権・クラス照合は未達であり、全体結果はobservation_incomplete、第6段階および本番稼働は未合格とする。キーの再許可を求める必要はない。二度目の1800秒試験は開始していない。

35分の資源観測は210回すべて有効、開始・終了の8サーバーと8起動ホストの所有識別が一致した。16プロセスのCPU合計は1コアを100%とする平均52.54%、最大85.57%（Docker・OSを含むPC全体値ではない）。最大Private3.204GB、WorkingSet0.754GB、最小空きRAM10.610GB、AC接続を維持した。温度・GPU・性能SLO・最大収容人数は未検証。スナップショット間隔の接続別平均約581〜715ms、最大11463msも記録し、性能合格とは扱わない。

終了後の読み取りDB確認は全48root・全56滞在記録Closed。今回8人のrootはsessionEpoch1/class0/revision0で、再ログインepoch2は未成立だった。今回の保存コマンド0は設定saveEverySeconds0と一致するが、保存負荷・報酬・死亡記録の検証を代替しない。空のSQL集計nullをPowerShell配列のCount1として表示した初回出力は、実コマンド1件を意味しない。再ログインDB比較falseは保持した。

08:33UTCの所有プロセス照合で同じBundle654/boot1c8c/g10の8プロセスが稼働、4ゾーンの実metricsは各0人、MAIN負荷プロセスは終了済み。独立レビューはCP0（終了観測窓）だけapprove、試験全体changes required。CP0はGateway終了処理の健全性や再ログイン復旧を承認するものではない。死亡・座標・所有権の受入条件は変更していない。

証拠は `outputs/startertown-zone-stage6-20261001/` の上記prefixにある `-outcome-summary.json`、`-resource-summary.json`、`-final-status.json`、`-final-metrics.json`、`-final-db-aggregate.json` と `load-native-v5-1-independent-review.md/json`。再ログイン拒否の原因を調査中。

2026-10-02 19:16 JST更新：v6は実Gateway1ケース・native fixture10・self236と独立レビュー後に実行した。最初のDiscoveryは親側publication deadline失敗を保存し、retry1は前後のnative所有識別とcleanupを照合して成功。続くClosureFocusedは純観測30.004582秒・最小8ownerを維持したが、正常切断後のfour_zone_zero_players_before_reloginが60.0008035秒でtimeout。4Zone各2人のsession entityが残り、fresh login・SessionRetiring待機・再Helloは未到達（retry0）。再ログイン待機を実機合格とは扱わない。独立実機レビューはchanges required。

readonly DBは今回8root一意対応、全履歴placement Closed+final event非null、sessionEpoch1/class0/revision0/コマンドCOUNT0。再ログインepoch2・新bindingの比較falseを保持した。09:54UTCのRuntimeは同じbundle654/boot1c8c/g10の8ownedプロセス稼働、MAIN試験プロセス終了済み。CP0 cleanup、第6段階、本番稼働はいずれも未合格。サーバー再起動・強制退役・DB更新・二度目の1800秒負荷は行っていない。

承認済みの固定14系列カウンター補助を新ファイル名で既存private incomingに置き、Runtime/補助hash・Gateway child/host・9184 listenerの所有識別を確認して2回read-only取得した。10:15:20～10:16:20UTC、実測60.2753508秒でsamebindingを維持。CloseReady受信+247、SourceRetire送信+64、SourceRetireReceipt受信/Confirm送信/Applied受信は各+0。欠測系列はnullとし0扱いしない。これらはプロセス累積かつhandler認証前のカウンターであり、今回8接続への対応・処理成功・物理退役を証明しない。既存8actorを保持してsource条件と照合中。

最新証拠：closure-v6-1790930725391-retry1-run/report.json、同prefix-final-status.json/-final-metrics.json/-db.json/-db-comparison.json、v6-live-independent-review.md/json、v6-retirement-counters-first.json/second.json/comparison.json。死亡・座標・所有権の検証条件は維持する。

2026-10-02 19:25 JST：19:21のowned MAIN forwardによるread-only再確認も4Zone各2。個別actor identityは未証明。限定source RCA（v6-counter-source-investigation.md/json）は共通C2 tuple生成/検証の項目整合、直接class/revision/command epoch拒否条件無しを確認したが、実wire tuple一致やlease原因を未検証とする。PG Closedだけによる自己deadlockは導けない。既存APIではZone受信/認証/Ready exact/request/lifecycle/foreign cleanup/leave/receiptのexact gateを区別できず、同じcounter窓や新負荷の反復だけでは解決しない。追加有限gate診断の設計を別工程とし、現在memory/boot・失敗証拠を維持する。新サーバー配備、正常/強制停止、DB更新、第二1800秒試験はこの追調査中に行っていない。

## 2026-10-02 20:34 JST：リース維持の改善とUnityビルド

Source15成功manifestと一致する凍結ソースで、CloseReady後31秒待機すると30秒Activeリースが失効し、初回SourceRetireが拒否される機構を6ケースで再現した。実NOTE旧8件への原因・cohort対応は未証明。検証済みnormal-closeだけの同一リース維持、attached→detached責任移管、mainloopのpeer再検証、workerの期限・revision検証を追加し、遅いrenew応答で失効を復活させない。同じTTL、fence、所有権、死亡・座標・保存条件を維持する。

凍結修正版は関連component128件、actual RemoteLeaseを使うnative18件が成功。native HTTP authorityはMAIN隔離の模擬実装で、NOTE/Redis実機の証明とは分ける。新テスト属性のUnity付属NUnit非互換による初回compile失敗を保存し、互換属性だけ修正して10件再確認した。二回目の実Unity 6000.3.16f1ビルドは四Zone成功/errors0、3124入力・1488成果物のhash照合不一致0、7修正ソース一致、四sceneレイアウト・byte不変。成果は outputs/town4-stage6-server16 と stage6/server16-build-verification.json、検証は normal-close-lease-fix-validation/ に固定した。独立レビュー最終成果待ち。

20:32 JST read-only StatusはNOTEの同bundle654の8owned child/host/taskが稼働継続。停止・新配備・負荷再起動・DB更新は未実施。PG Closedだけでは旧8件のsidecar/journal/receipt recovery証明にならず、通常CP1の停止条件は未成立。旧状態を保持した新空診断環境の完全endpoint/保存先隔離を設計し、CP1/CP2ツール準備は独立worktreeで検証中。アーカイブ展開だけで復元受入・Stage6合格としない。第7段階は計画準備のみで切替未実施。

## 2026-10-02 21:30 JST 継続調査と隔離試験準備
- 改善版Server16はNOTEの新規保存先に転送・展開済み。1488ファイルのSHA一致を確認。アプリは未起動、既存bundle654/Runtime7/g10は保持。
- Runtime8 revision2はP1タスク完全照合/P2ロック後config SHA照合を修正し、静的・保存fixture範囲の独立承認。実CP0・復元・旧残存placementの安全な停止は未証明。
- 新規FreshDiagnosticのS4U/LocalMachine設計v5は独立承認。TLSはpublic DERのみ形式確認をconstructor前に行い、旧秘密鍵コピーなしで既存MachineStoreを厳格検証する契約。Runtime9実装中、NOTE起動は未実施。
- 新規MAIN/NOTE照合collectorは固定17ポートと全8プロセス所有権を検査し、PS7/PS5.1で各19のpure checks成功。実Runtime9 API結合・実機・独立レビューは別判定。
- Stage6Accepted=false / ProductionReady=false。第7段階は準備資料のみで実切替なし。既存の失敗記録・1800秒試験結果は変更せず保持。

## 2026-10-03：空DB初期化経路の改善とLOCAL実証

空のPostgreSQLにschema V6だけを適用する旧経路には、V5とplayer/guild移行の前提不足があった。正式な空の移行計画生成、V1、player/guild freeze、player apply、V2/V3、guild apply、V4/V5/V6、schema statusの順へ改めた。Ready状態をSQLで直接変更していない。

実経路の初回検証では、公有artifact生成後に権限確認が失敗した。別の限定再現で、厳格なowner/SYSTEM権限を既に持つファイルへDACLを再設定するとPrivilegeNotHeldExceptionになることを確認した。Runtime10 R4では既に厳格なACLは再設定せず検査し、未知の権限や保護済み権限の不一致は拒否する。元のNOTE Init3の失敗原因との対応は未証明として保持する。

MAINの新規所有PostgreSQL fixtureでは修正版の正式12呼出が12.0361965秒で完走し、28実行記録、Ready/batch/plan対応、45パスの厳格なACL、試験用container/volume削除を確認した。独立レビューは `runtime10-module-pg-results-independent-review/report.md` に保存。以前の失敗記録は保持し、既に成功した試験は重複実行していない。通常完走の実測値から最悪時の処理期限を保証しない。

NOTEへの新規初期化、8接続30分、新SID・最終DB、旧8件の正式保存結果、障害・隔離復元・現行版のログイン前復旧は引き続き必要。Stage6Accepted=false、ProductionReady=false、第7段階の実切替は未実施。

## 2026-10-22：切断後の再ログイン拒否の原因と、今の develop での確認

10-02 の8人×1800秒試験で、正常切断後に4ゾーンが0人になってから再ログインした8人全員が SessionRejected になった件の結論。

- 当時の拒否理由は `SessionRetiring` と判断する。根拠は、全8件で受信パケットの残りが25バイトで、型hash 8バイトと文字列長2バイトを引いた15バイトが `SessionRetiring` の15文字と一致すること（`outputs/startertown-zone-stage6-20261001/relogin-retirement-source-investigation.md`）。当時の配備版 Gateway は、ゾーン側のローカル退出と受領のあと、Zone の Applied を受けて退役を終えるまで、同じユーザーの Hello を `SessionRetiring` で拒否していた。試験ツール v5.1 は Zone 0人を見た直後に Hello を送り、最初の拒否で失敗にしていた（RemoteBot が理由を捨てていた）。そのため Progress への新 Register が行われず、DB に epoch2 ができなかった。拒否そのものは設計どおりで、再送しなかったことが直接の原因。
- 当時は、退役が終わらない場合の上限がなく、クライアントも再送しなかった。今の develop では 6667bec5b で、退役に30秒の上限を設け（超えると既存の置換・復旧経路へ渡して RecoveryRequired で返す）、Unity クライアントが `SessionRetiring` のとき Hello を最大12回・約45秒再送する。また v6 で出た「CloseReady 後31秒待つと Active リースが切れて SourceRetire が拒否され、ゾーンに entity が残る」問題は、Zone 側のリース維持（`ZonePlacementOutboxRuntime` の normal-close maintenance、`ZoneNormalCloseLeaseMaintenanceTests`）として develop に入っている。
- 回帰テスト `backend/gateway/GatewayServer.Tests/StarterTownStage6ReloginActualHostTests.cs` を追加した。実 Gateway UDP・実 Progress HTTP・PostgreSQL・Redis を使い、Zone は通信の模擬で動かす。4ゾーン（StarterTown/East/West/South）に2人ずつ入れて職を変える → 全員を正常切断 → 全ゾーンが SourceRetire の受領を返した直後（当時と同じ時点）に新しい SID で Hello を送り、8人全員が `SessionRetiring` だけで拒否され、新しい Commit も epoch の変化もないことを確認する → Applied を送り、Gateway の切断待ちが0件、旧セッションが残らず、全 placement が Closed（final event あり）であることを確認する → Hello を再送し、8人全員が別のゾーンに epoch2・新 SID・職と revision を保ったまま入り、Active な placement が新しいゾーンに1件だけあることを確認する。今の develop で製品コードを変えずに合格した。

NOTE の受入で確認すること（未実施。実施するかはユーザーが判断する）:

1. 試験ツールが、再ログイン時の `SessionRetiring` を再送で待ち（v6 の RetirementHello）、`SessionRetiring` 以外の拒否は失敗として扱うこと。待機の上限は、Gateway の30秒の上限より長くすること（今のツールは1秒間隔・最大60秒で、条件を満たす）。
2. 正常切断のあと、Zone 0人に加えて、DB の全 placement が Closed（final event あり）になること（Gateway の切断待ちの件数はテスト用の内部 API でしか見えないので、NOTE では再ログインの成否で確かめる）。v6 で起きた各ゾーン2人ずつの残留が、リース維持の修正を入れた bundle で再発しないこと。
3. 再ログイン後、8人全員の root が session_epoch=2 になり、新 SID の placement が1件だけ Active で、職と revision が切断前と一致すること。
4. 30秒の上限を超えて RecoveryRequired で返った人がいれば、その数と理由を記録すること（設計どおりの安全側の拒否で、合格にはしない）。
