# 永続化移管の継続記録（2026-09-12）

## 統合済みの範囲

統合用 worktree は `P:/UnityProjects/SeamlessMMO-persistence-completion`、ブランチは `codex/persistence-completion`。以下は `ac7bd96d` 時点の記録であり、通常進行移管全体の完了や稼働切替を意味しない。

- C1 の Zone outbox 所有権・保存領域検証を `96a4d1c9` へ統合済み。
- クライアントの通常進行一括反映を `4b6c1902`、最終 invalidation ACK の接続保持を `43c81958` へ統合済み。
- Gateway の BatchSequence 上限到達時の terminal／ACK／切断順序と、遅延 completion の接続照合を `4cee98e6` へ統合済み。
- G3-A のギルド HTTP・acceptance claim 基盤は統合済み。G3-B1 の Gateway bridge は独立レビュー・commit 済みだが、この記録時点の統合先には未反映。

最終 ACK 待ちでは、開始時の session 参照、peer、接続世代、所有権 token、consumer 全項目が現在値と一致するときだけ切断処理へ進む。状態反映前の同じ照合も必要とし、不一致では反映と ACK を行わない。

## この統合版の検証

| 検証 | 結果 | 記録 |
|---|---|---|
| Gateway 全体・パケット定義一致 | 804 / 804 成功 | `C:/Temp/seamlessmmo-cd-integrated/CD-integrated-full.trx` |
| Unity 6000.3.16f1 EditMode 全体 | 576 / 576 成功 | `C:/Temp/seamlessmmo-cd-integrated-unity.xml` |
| E2E 全体・fixture 修正前 | 35 成功、9 失敗 / 44 | `C:/Temp/seamlessmmo-cd-integrated-e2e/CD-integrated-e2e.trx` |
| E2E 全体・fixture 修正後 | 44 / 44 成功 | `C:/Temp/zone-lease-e2e-fixture/ZoneLeaseE2E.trx` |

E2E の 9 件は、Redis 構成の ZoneManager 起動に新しく必要となった outbox lease credentials をテスト fixture が渡していないことによる。専用 worktree `P:/UnityProjects/SeamlessMMO-zone-lease-e2e-fixture` で、fixture ごとに異なる Active／Recovery 値を生成して起動時に渡す修正を実施した。再起動では同じ fixture 値を保持する。Sol の独立レビュー承認後、Terra が `0581e350` を commit し、`ac7bd96d` へ統合した。修正版の全 44 件が成功し、統合先と検証済み commit の Git tree が一致することも確認した。サーバー本体の必須設定検証は変更していない。

Docker Engine 29.6.2 の応答を確認済み。以前の Docker Desktop Inference manager のエラーに対する factory reset や DB データ削除は行っていない。過去のテストホスト停止は原因未確定であり、後続試験の成功だけで原因解消とは扱わない。

## レビュー工程

実装は Terra、従来範囲の独立レビューは Sol が担当した。CMax 最後の指摘修正は、Sol の再開・新規呼び出しがエージェント作成上限で拒否されたため、規約のレビュー担当利用不可時の条項に従って親担当が独立レビューを代行した。親担当は対象差分・照合の直接テストを確認し、修正版全体で 785 件成功・既知の未統合パケット不一致 1 件を確認してから承認した。Terra が `b914f293` を commit し、親担当が Git 統合工程を実施した。統合後は上表のとおり不一致も解消した。

## 残作業

### 利用制限解除後の再開時点

Docker Engine 29.6.2 の応答を再確認した。以下の追加成果は専用 worktree 内のものであり、上記の統合版にはまだ含まれない。

- G3-C クライアントは `62413c1c`、`d0ae7158` で commit 済み。Sol の独立レビュー承認済みで、`C:/Temp/GuildC2FullEditMode.xml` は 605 / 605 成功。G3-B2 と統合した実通信確認は残る。
- G3-B2 は claim 例外時の処理枠回収、招待・辞退、Redis GuildChanged による正規状態の再読込、legacy 経路の無作用、終了後の遅延応答の無作用を実ホストで検証した。`C:/Temp/GuildB2Claim.trx` は 14 / 14、`GuildB2InviteDecline.trx`、`GuildB2ChangedLegacy.trx`、`GuildB2Shutdown.trx`、`GuildB2Phase6Legacy.trx` は各 1 / 1 成功。同ディレクトリの `GuildB2GatewayAll.trx` は 825 / 826 成功。残る packet parity 1 件は Unity 定義の未統合差分であり、統合後の解消確認を必須とする。全体独立レビュー中、未 commit。
- C2 staged spawn は Ready 前の他プレイヤーへの非表示を実通信で確認し、`C:/Temp/c2-staged-spawn-editmode-final.trx` は 544 / 544 成功した。ただし、その後の独立レビューで、取消済みの古い instantiate 完了が同一 session の新しい参加を削除できる競合を検出した。差し戻し中であり、上記成功を承認済みの根拠にはしない。
- E1a のイベント codec・HTTP transport は独立実行した Gateway テストが 817 / 817 成功し、Unity/backend の固定保存バイト列も一致した。ただし、応答 JSON のフィールド欠落・余剰・重複の厳格検査と HTTP request 4096 / 4097 byte 境界の直接検証が不足し、差し戻し中。E1b の配送 bridge、lease 検証、Unity sender は未実装。

現在の追加実装担当は Terra / high、独立レビューは Sol / high、いずれも `fork_turns: none`。以前の G3-B2 recorded-command 部分は、Sol の呼び出しが上限で拒否された際に親担当が独立レビューを代行しており、この記録と区別する。

### 再レビュー後の統合

- C2 staged spawn の競合は exact pending 参照・peer・join version・entity 所有権を照合して修正した。同一 session の再参加が準備中／Ready 済みの直接テストを含め、`C:/Temp/c2-staged-spawn-editmode-reviewfix.trx` は 546 / 546 成功し、Sol が承認した。続く worker budget 修正も Sol が独立実行した `C:/Temp/c2-workerbudget-independent-review.trx` で 18 / 18 成功し承認済み。C2 全体は cleanup 配線などが残り、未 commit。
- E1a は strict JSON と本番 serialization 境界を修正し、関連 13 / 13、Normal を含む 58 / 58 成功、Sol 承認後に `bc0543cb` を commit。統合先は `09a2c86d`。E1b は引き続き未完了。
- G3-B2 の最終レビューで追加検出した Redis `TryIssue` / `TryRemoveExact` の例外伝播を修正した。実ホストで例外後の正常処理継続も含む `C:/Temp/GuildB2StoreContainment.trx` は 15 / 15 成功し、Sol 承認後に `8c32dc27` を commit。
- G3-B1 を `45dbd7bf`、G3-B2 を `66d6e0dc`、G3-C を `da45ef95` と `4dd204d8` へ統合した。テストファイルの競合は既存の CMax と新しいギルド終了・再起動テストを両方保持し、最終切断する CMax を後に配置して解決した。
- この競合解消は Sol が元 B2 と統合基点に対して独立比較し、両テストブロックの保持、fresh host への再接続、重複 PartyState 購読だけの除去を確認して承認した。
- `4dd204d8` の Gateway 全体は `C:/Temp/guild-event-integrated/GuildEventIntegrated.trx` で **855 / 855 成功**。上記の packet parity 失敗は解消した。Unity 全体は `C:/Temp/guild-event-integrated-unity.xml` で **606 / 606 成功**、既存 E2E 全体は `C:/Temp/guild-event-integrated/GuildEventIntegratedE2E.trx` で **44 / 44 成功**。実 Gateway／Unity の対向試験は未完了であり、同 commit を基点とする `P:/UnityProjects/SeamlessMMO-guild-unity-integration` を用意した。
- E1 の lease validator は期限切れ・入力境界・容量・HTTP・資格情報分離・Redis exact tuple の追加検証後、Sol が承認した。source `7af3f1d6` を `e14c5cec` へ統合済み。Gateway 全体は `C:/Temp/lease-integrated/LeaseIntegratedGateway.trx` で **863 / 863 成功**、E2E 全体は `C:/Temp/lease-integrated/LeaseIntegratedE2E.trx` で **44 / 44 成功**。初回 E2E は親担当の並行ビルドが同一 obj 出力で競合して開始前に失敗したため、Gateway 検証終了後に順次再実行した。Unity ソースはこの lease 統合では変更していない。

### 追加の配送・回収検証

- E1c Gateway bridge は authority の await 後再確認、Recovery generation の制約、Dispose と completion enqueue の競合を修正し、Sol が承認した。source `3920e66b` を `377327ad` へ統合し、`C:/Temp/bridge-integrated/BridgeIntegratedGateway.trx` は **872 / 872 成功**。UDP/MainTick と Unity sender の接続はまだ含まない。
- C2 の実ホスト試験では、timeout → Cancel → cleanup proof → fresh consumer による Close(0) → Ack 欠落 → Zone 再登録 → Ack retry → exact receipt → 新しい placement の参加が成功した。32 個の実 UDP client で容量上限と exact receipt のみによる解放、StorageUnknown と generation 不一致の Close 抑止も確認した。所有者交代と終了中の遅延応答の直接試験、全体レビューは残る。
- G3 実 Gateway／native Unity 対向試験は各 1 / 1 成功し、同じ操作 ID・入力の再送と単一 mutation、正規状態の Begin/End、pending clear を確認した。Sol は通信・アサーションを承認可能としたが、試験プロセスの期限と後始末が差し戻し中のため、まだ統合しない。
- Unity lease の `IsCurrent` が同期 HTTP renew を行い、main loop の保存受付・completion drain から呼ばれる点を確認した。Sol の確定計画に従い、I/O なしの local fence と worker の保存前後の権限確認、期限を更新しない check、proof 付き oldest read を分離して実装中。sender 本体はこの前提修正のレビュー後に進める。

### 参加・保存基盤と Gateway 成果物の統合

以下は `280172a6` 時点の最新状況であり、上の段階別記録を更新する。通常進行移管全体の完了ではない。

- G3 native 対向試験の後始末・期限を独立レビュー後に統合し、C2 の新しい参加経路へ fixture を更新した。C2 全体は Sol の最終承認後、`96bbd140` に統合した。参加確定前の Guild 6 入口、外部招待、変更通知、候補通知は HTTP／store／pubsub／Guild UDP の副作用を起こさず、参加後は正常に処理されることを実ホストで検証した。別の参加済みユーザーの操作も継続する。
- C2 統合の Redis 全体は **44 / 44**、通常設定の Gateway 全体は **914 / 914** 成功。記録は `C:/Temp/c2-guild-integrated/C2GuildIntegratedRedisFinal.trx` と `GatewayC2IntegratedFinalVerified.trx`。Unity 全体は 622 成功・失敗 0・native 専用 1 skip。専用 native 試験は backend／Unity とも **1 / 1、skip 0**（`C:/Temp/c2-native-guild/NativeC2IntegratedFixed.trx`、`C:/Temp/seamless-native-guild-5a7b7f3d34464233b4d5a6ffdacae29c.xml`）。LegacyProof を使う E2E は **44 / 44**（`C:/Temp/c2-e2e-integrated/C2LegacyProofE2E.trx`）。
- 試験修正の原因と証拠は [C2 記録](c2-remote-zone-outbox-admission_20260911.md) に残した。再接続時の初期 snapshot の待機不足、End 送信失敗前に届く 2 件の Member の期待値、native fixture の Prepare/Activate 未対応は修正済み。別の max-sequence timeout 1 回は原因未解明であり、後続全体成功を原因解消の証拠とはしない。Sol はこの残リスクを明示したうえで統合を承認した。
- E1d は I/O なしの local fence、worker の権限確認、同一権限の renew と proof 更新、enqueue の例外／実 worker 停止競合時の予約回収、保存前後の権限喪失を直接検証し、Sol 承認後に source `e9a26557` を `1b907416` へ統合した。組合せ検証は Unity **641 成功・失敗 0・native 専用 1 skip**（`C:/Temp/c2-e1d-integrated-unity.xml`）、ZoneManager **46 / 46**（`C:/Temp/c2-e1d-zone-manager/IntegratedLease.trx`）。
- E2a-1 の通信契約は `0bcc2f7a`、E2a-2 の shared runtime host／lifecycle 管理は `86a1a66a` に統合した。どちらも Sol 承認済み。E2a-2 の全 Unity は **648 成功・失敗 0・native 専用 1 skip**（`C:/Temp/e2a2-lifecycle/E2a2EditModeAllFinal.xml`）。接続の current-auth 照合、参加確定後だけの登録、登録内容の防御コピー、host 自身による終了時の回収を検証した。実ネットワーク adapter と gameplay はまだ接続していない。
- Stage 6 の LegacyProof 参照先分離は `fde8a3ab`、本番用 Gateway の DB 依存除去は `280172a6` に統合した。旧保存処理は専用 partial に分離し、本番用 Release publish の AssemblyRef／TypeRef／MemberRef／TypeDef／MethodDef と DB DLL 不在を検証した。source 検証は Gateway **916 成功・native 専用 1 skip**、旧保存 **41 / 41**、E2E **51 / 51**、remote artifact **7 / 7**。統合後も `C:/Temp/stage6-integrated/GatewayProtocolV2Aggregate280172a6.trx` の **6 / 6** と `GatewayRemoteArtifactAggregate280172a6.trx` の **7 / 7** が成功した。
- Stage 6 の承認は compiled protocol gate 1 のままでの成果物分離に限定する。本番 executable の通常 remote admission は未実証であり、core 試験の成功をその代わりにしない。構成・残る実装のレビュー後、最終候補で定数を一度だけ 2 へ変更し、その exact Release 成果物で TLS、通常参加、正規状態の反映順、multi-Gateway を実証してから全体を承認する。runtime の gate 回避設定は追加しない。

### 送信基盤と配置設定の追加統合

以下は `7bf7dde5` 時点の追加成果であり、通常進行移管全体の完了ではない。

- E2a-3 の有限 sender は Sol 承認後、source `1c680ac5` を `b32b5b14` へ統合した。イベントごとの送信 UUID、保存済みバイト列・hash の固定、5 秒再送、11 秒 proof 更新、現在の送信先だけからの terminal 受理、durable ACK 後だけの次イベント読込を確認した。focused は **10 / 10**、Unity 全体は **658 成功・失敗 0・native 専用 1 skip**（`C:/Temp/e2a3-sender/E2a3SenderFocusedFinal.xml`、`E2a3EditModeAllFinal.xml`）。
- Stage 6 の配置変更は Sol 承認後、source `da5271b1` を `7bf7dde5` へ統合した。Gateway の DB 環境変数・PVC を除去し、Progress の private TLS endpoint、Gateway の CA、ZoneManager の Redis registry と権限別 credential、base／multi の Auth 配置を整えた。Gateway／Progress／ZoneManager の Docker build と GatewaySecurityOptions **20 / 20** が成功（`C:/Temp/stage6-deployment/GatewaySecurityOptionsStage6Deployment.trx`）。配置検証 script は synthetic 環境で compose と Kustomize の実出力を検査し、誤設定 4 種類の拒否も成功した。
- 配置試験は構成とビルドの確認に限定する。実 TLS 接続、通常参加、30,000 CCU を実証したものではなく、compose up／kubectl apply／push は実行していない。CI の Progress image 生成・同一 SHA 配置と、旧 Gateway SQLite backup の移管は最終候補の前に整合させる。
- Unity adapter は直接試験 **5 / 5**、全体 **663 成功・失敗 0・native 専用 1 skip**まで進んだが、初期化失敗時の回収と終了時の pump をレビュー修正中であり、まだ統合・承認していない。Gateway adapter は上記統合基点から実装中。

### Unity adapter・CI の追加統合

以下は `693286cf` 時点の追加成果であり、上記の Unity adapter レビュー中・CI 未整合という記録を更新する。

- Unity adapter は初期化失敗時の回収、終了時の単一 pump、接続枠が空いた後の peer 昇格、queued Ready の終了後無作用を修正し、Sol 承認後に source `5300e3b2` を `babbe70f` へ統合した。直接試験は **8 / 8**、Unity 全体は **666 成功・失敗 0・native 専用 1 skip**（`C:/Temp/e2a-adapter/GatewayZoneEventTransportAdapterDirectTests.xml`、`AllEditMode.xml`）。Gateway 側と組み合わせた実対向試験の完了を意味しない。
- Stage 6 の CI／backup 整合は Sol 承認後、source `002b8d58` を `8b8e18a8` へ統合した。CI は Progress を含む 4 image を同じ SHA で配置する。既存 SQLite backup は Auth 専用となり、restore 手順は候補の整合性を確認してから現行 DB を退避する。外部 Progress PostgreSQL の backup／監視は、この変更では実装・実証していない。YAML と実 Kustomize 出力、誤設定の拒否、復元順序の検証が成功した。CI 起動・実配置・公開は行っていない。
- [Stage 5F 計画](stage5f-gameplay-lifecycle-plan_20260912.md) は、今回承認された Sol のプランナー代行で整理し、独立レビュー後に `dd3ce5b8` へ記録した。`693286cf` で、runtime／worker の保存予約だけは Unity adapter 統合後に先行可能とした。通信契約の変更と gameplay 接続は、両側 adapter の統合を待つ。

### 保存予約と Gateway adapter の追加統合

以下は `147712c0` 時点の追加成果であり、上の段階別記録を更新する。通常進行移管全体の完了ではない。

- runtime／worker の一度だけ使用できる保存予約を、Sol 承認後に source `d9856e08` から `3cd6247c` へ統合した。予約時にはイベント UUID と連番を消費せず、Commit／Cancel と終了処理の競合、件数・バイト数・worker 枠、障害時の回収を検証した。focused **46 / 46**、Unity 全体 **674 成功・失敗 0・native 専用 1 skip**（`C:/Temp/stage5f-runtime/reservation-focused-runtime-ticket-final2.xml`、`editmode-runtime-ticket-final2.xml`）。送信テストの ACK 開始前・完了前の待機競合も、因果順を確認する修正で解消した。
- Gateway adapter は Sol の最終承認後、source `4c07390c` を `147712c0` へ統合した。参加受理前に確定通知用の枠を予約し、受理後は内容を変えず、現在の同一 Zone 接続へ再送する。実 UDP 試験で、再接続後の内容一致、誤った受領確認の拒否、正しい受領確認による解放、新しいユーザーの入場を確認した。worker は接続登録辞書を参照せず、凍結した登録インスタンスと atomic current flag で権限を照合する。
- 実 ZoneManager HTTP／Redis と本番 Gateway client／bridge を通す試験で、ZoneManager の既定 camelCase 応答と既存 PascalCase 契約の不一致を検出した。lease HTTP の全 5 応答で PascalCase を明示し、実権限取得・検証から fake Progress へのイベント POST、Zone への terminal、処理枠の返却まで確認した。Progress 本体への実書込みや Unity 実対向をこの試験の証拠には含めない。
- 最終記録は `C:/Temp/e2a-gateway/` の `E2aGatewayFinal.trx` **932 成功・失敗 0・native 専用 1 未実行**、`E2aBackendE2EFinal.trx` **51 / 51**、`zone-manager/E2aZoneLeaseHttp.trx` **8 / 8**、`E2aActualHostAcceptance.trx` と `E2aC2CommitReceiptReconnect.trx` が各 **1 / 1**。途中の E2E 失敗は publish 成果物と新しい必須 validator credential のテスト設定を揃え、全件再実行で解消した。
- [イベント受信上限の計画](stage5f-bounded-event-network-plan_20260912.md) は `f37f98bd`／`3c0d551d` に統合したが、まだ未実装。専用 channel、再構築前の認証・件数・保持メモリ・期限の制限と V1 互換を後続 slice で実証する。protocol gate は 1 のままである。

### 入場用途の通信契約の追加統合

以下は `f286d9c4` 時点の追加成果であり、native fixture を含む Step 1 全体の最終受入はまだ完了していない。

- `AdmissionPurpose`（`Initial` / `Transfer`）と `TransferId` を、両側の C2 全 8 型、検証、コピー、比較、確定通知・受領確認へ伝播した。Gateway の通常入場では Ready の用途が `Initial`、Transfer ID が空であることを照合し、不一致の応答を通常入場へ変換しない。Sol 承認後、source `4c4b8982` / `41eca709` / `260e7eeb` / `3120ffce` を `97ec84f4` / `13be3a15` / `6c7ab9d3` / `f286d9c4` へ統合した。
- Gateway 全体は **933 成功・失敗 0・native 専用 1 未実行**（`P:/UnityProjects/SeamlessMMO-zone-event-transport/backend/gateway/GatewayServer.Tests/TestResults/AdmissionPurpose.GatewayFullPollfix.trx`）、Redis は **45 / 45**。不正 Ready の処理済みを同じ通信経路の後続更新で確認し、副作用なしと、その後の正しい Ready による確定を直接検証した。全体試験での既存クライアント処理不足は、両クライアントを待機中に pump する修正後に再検証した。
- Unity 本番変更を含む全体は **675 成功・失敗 0・native 専用 1 除外**。後から追加した Transfer と不正値の直接試験はそれぞれ **1 / 1**。現行の不正値 6 ケースを含む結果は `C:/Temp/AdmissionPurpose-invalid-matrix-final-20260912-121602.xml` に保存した。全体検証後の変更と直接試験の対応を Sol が確認した。
- native fixture は別 worktree で検証中。統合後に E2a と既存 Guild の fixture を `Initial` / 空 Transfer ID へ更新し、両 native 対向試験と packet parity を再確認する。これが済むまでは Step 1 全体の最終受入、実 Transfer、訪問イベント、通常進行移管の完了を主張しない。
- 後続の採取用記録照会は、既承認 Step 4 の独立 backend slice として先行する。現行 DB consumer の照合と旧 consumer を無効にする fence、同じ user lock の下で記録済みかを確認する。未記録照会は採取の再実行や状態更新を行わない。Gateway の permit 配線はこの先行範囲に含めない。

### native 対向・Step 1 最終受入と採取用照会の統合

以下は `6d3db983` 時点の最新状況であり、上の native 未完了・Step 1 最終受入待ちという記録を更新する。

- イベント 2 件の保存・配送・ACK、確定通知の再接続再送と exact receipt による回収を、実 Gateway／Redis／native Unity の対向で検証した。Progress と lease HTTP は fixture であり、実 Progress DB のイベント処理を証明する試験ではない。子プロセスの PID・開始時刻・実行ファイル照合、共有期限内の回収、起動／登録失敗時の所有権、例外・残存の報告を含む直接試験 **23 / 23** と独立レビュー後、source `640ae397` を `dd174956` に統合した。
- 初期入場の `Initial` / 空 Transfer ID を両 fixture の生成・コピー・比較・受領確認へ反映し、Sol 承認後に source `edb9305f` を `6d3db983` に統合した。backend wire **7 / 7**、Unity packet roundtrip **37 / 37**、イベントと既存 Guild の native 試験はそれぞれ backend／Unity とも **1 / 1、除外 0**。起動した Editor の残存もないことを確認した。証拠の絶対パスと実証範囲は [native 対向記録](e2a-native-unity-zone-event-pair.md) に記載した。これにより Step 1 の native／parity 条件を含む最終受入は完了した。
- 採取の記録照会 API は Sol 承認後、source `884308aa` を `13d42ed5` に統合した。現在の DB consumer と旧操作を別々に照合し、同じ user lock の下で Recorded／NotRecorded を判断する。照会で採取を実行せず、状態・連番・cooldown・結果・revision・outbox を変更しない。実 PostgreSQL focused **16 / 16**、HTTP route **2 / 2**、ProgressServer 全体 **358 / 358**。自己照会を数えない待機条件と、同一 session の所有者交代も直接確認した。これは Step 4 の backend 照会部分だけの完了であり、Zone の採取許可と Gateway の連携は残る。[照会 API 記録](stage5f-gather-recorded-query-evidence_20260912.md) を参照。
- 後続の戦闘保存予約・死亡確定と、既承認のイベント受信上限を専用 worktree で進める。既存 `RemoteProgressCoordinator.RefreshAsync` は apply 後に ACK するため、Step 5 の表示処理にはそのまま使わず、正規状態の一時保持と ACK 後の表示を分離する。protocol gate は引き続き 1 であり、通常進行移管全体の完了ではない。

### 戦闘保存予約・死亡確定の統合

以下は `902bee3e` 時点の追加成果である。

- Step 3 は Sol の独立レビュー承認後、source `56a7c930` を `902bee3e` に統合した。プレイヤーから敵へのダメージは filter 前に保存容量を予約し、致死時は保存完了まで HP・死亡通知・消滅・旧報酬通知を確定しない。非致死・無効化・filter 例外では予約のキャンセル完了を main loop で受けるまで再利用を抑止する。終了前に受け付けた予約、敵の世代、現在の session／placement の一致も照合する。
- 通常攻撃・スキル・飛翔体・反射の入口と、実 peer を使う死亡通知の因果を直接検証した。focused は **31 / 31、23 / 23、11 / 11**。Unity 全体は **705 成功・失敗 0・native 専用 2 除外**（`C:/Temp/PendingDeathAdmission.full3.20260912.xml`）。詳細と限定範囲は [死亡確定の記録](stage5f-step3-pending-death-evidence_20260912.md) を参照。XP 等の正規状態を ACK 後に表示する Step 5 と、通常進行移管全体の完了を意味しない。
- 次の採集許可は、通信契約と Zone／runtime の容量予約を先行し、Gateway の HTTP 実行・記録照会による収束は別の実装工程で接続する。ネットワーク受信上限は下記の追加統合でライブラリ・配布物・利用側の受入まで完了し、認証 policy・必須容量・channel 3 のアプリ接続は残る。

### 受信上限ライブラリと配布パッケージの統合

- Sol の独立レビュー承認後、source `cf8a07b1` を `d1d31ac8` に統合した。LiteNetLib 2.1.4 の固定ソースを基に、独自 ID `Seamless.LiteNetLib.Bounded` / `2.1.4-bounded-event-network.1` で配布する。channel 3 の断片・再構築バッファに加え、完成後の待機パケットとアプリが保持する reader も返却まで予約を保持する。二重返却、同じ処理 batch 内の例外後通知、停止・切断時の回収を含む直接試験は **24 / 24**。
- 異なるビルド先で両 TFM の DLL ハッシュが一致し、空の専用キャッシュで backend 5 利用側の restore／Release build と DLL 一致を確認した。ローカル配布物の欠落時は別配布元へ切り替わらず拒否する。wire **7 / 7**、Unity packet roundtrip **37 / 37、除外 0**。固定記録は `C:/Temp/bounded-event-network/bounded-package-checkpoint-evidence-final.json`、再生成手順とハッシュは `third_party/Seamless.LiteNetLib.Bounded/build-bounded-package.ps1` と `artifacts/nuget/` の manifest に置く。
- これはライブラリと配布物の受入であり、認証済み接続への policy 設定、必須容量設定、イベント専用チャネル、計測、native 対向への適用は後続工程である。protocol gate は 1 のまま。

### 採集許可の Zone／runtime 部分の統合

- Sol の独立レビュー承認後、source `b5f7dd75` を `568e30ef` に統合した。採集許可の 4 種の通信型、戦闘保存と容量枠を共有する操作予約、現在の接続・placement の照合、main loop での解放完了後だけの受領確認、上限付きの再送を接続した。予約ではイベント UUID・連番・journal を消費しない。故障確定時の回収と、結果未確定時の保持を区別する。
- 最終 Unity 全体は **721 成功・失敗 0・native 専用 2 除外**（`C:/Temp/GatherPermitZoneRuntime-full-final-20260912-1100.xml`）。connector **11 / 11**、registry **10 / 10**、shutdown **2 / 2**、backend wire **8 / 8**。旧接続からの解放拒否、飽和時の再送、故障後の古い許可拒否、worker 停止・投入失敗・最終解放失敗時の回収を直接確認した。詳細は [採集許可の記録](stage5f-gather-permit-zone-runtime-evidence_20260912.md) を参照。
- これは Zone 側の許可・容量予約の受入であり、Gateway の HTTP 実行前の許可待ちと、所有者交代時の記録照会・結果収束は未接続。次に共通ハッシュと Gateway の記録照会クライアントを実装し、その後に状態管理を接続する。

### Gateway の採集記録照会クライアントの統合

- Sol の限定承認後、source `93ac716f` を `773b67f4` に統合した。既存 DB のコマンドハッシュ形式を変えず共通化し、Gateway に採集の read-only 記録照会を追加した。送信前に現在・元の所有者情報とコマンドを凍結し、応答を元のコマンドへ照合する。HTTP 失敗や不正な応答を `NotRecorded` へ変換しない。
- Gateway focused **70 / 70**、Progress focused **18 / 18**、Progress 全体 **360 / 360**。Gateway 全体は旧 bounded package `.1` の 3 チャネル停止時例外を起点に **928 成功・35 失敗・2 除外**となり、成功証拠から除外した。修正済み `.2` を含むネットワーク作業の統合後に、aggregate の Gateway 全体を再実行する。詳細は [照会クライアントの記録](stage5f-gather-gateway-client-slice-a-evidence_20260912.md) を参照。
- 許可前の HTTP 更新を止める Gateway の状態管理は次工程であり、このクライアント追加だけで採集連携全体を完了したとは扱わない。

### 現在の未完了範囲

- E2a: 両側 adapter と native Unity／Gateway 対向は統合済み。実 Progress DB・最終 Release 成果物を含む全体検証は後続に残る。
- Stage 5F: イベント配送、戦闘保存予約・死亡確定、Zone 側の採集予約は統合済み。Gateway 側の採集制御、正規状態の ACK 後の表示、placement の drain／seal／close、Zone 遷移・復旧、受信上限のアプリ接続が残る。
- Stage 6: DB writer を含まない成果物、Docker／Kubernetes の配置、CI／backup の整合は統合済み。最終候補で TLS・正常 remote admission・Gateway の DB 接続ゼロを実証する。
- 全体 E2E、障害・再起動・fixture 移行・容量の証拠を更新し、最終レビューを行う。

30,000 人は設計目標であり、30,000 CCU の実測保証ではない。実サービスへの切替や公開は行わない。元の `SeamlessMMO` worktree にある既存変更は保持する。
