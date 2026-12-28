# Stage 5E-D client command pending

通常 progress command は `ClientProgressCommandState` が 1 セッションにつき 1 件だけ保持する。最初の送信前に operation、操作 payload、v2 metadata、`NetPacketProcessor` が書いた正確な control-channel bytes を凍結する。再接続では DTO を再構成せず、その bytes だけを同一 UserId と Gateway の `SessionAccepted.SessionId`（signed AuthSessionId）の組へ再送する。raw auth token は pending に保存しない。

新しい `SessionAccepted` は最新の command metadata を記録するが、既存 pending の epoch、sequence、expected revision、payload、identity を書き換えない。別 account/auth の accepted では旧 pending を送らず、pending が残る間は新規 command も送らない。disconnect、re-Hello、scene load は pending を消さない。

`ProgressTerminalPacket` は protocol、operation、epoch、requested sequence、現在 accepted identity のすべてが pending と一致し、かつ recorded の既知 outcome または明示的な非記録 terminal outcome の場合にだけ完了する。Busy、OutboxBackpressure、Unavailable、Canceled、Unknown と不一致/遅着 terminal は pending を維持する。現在より新しい revision の成功には、同じ ReliableOrdered stream 上で対応する状態 bundle の完了が先行する必要がある。すでに反映済みの revision 以下の保存済み結果は、状態を巻き戻さず terminal だけで確定できる。最終 `BatchSequence` の invalidation 後も、この合法 replay と非記録 terminal は pending を通常どおり確定できるが、Gateway の ACK peer を退役させない。

状態は `ProgressStateBatchBeginPacket` と `ProgressStateBatchEndPacket` の間で検証・保留する。Admission は完全な bundle と Accepted、Command は対応する bundle と terminal がそろってから反映する。Invalidation は可変状態の完全な bundle を End で一括反映し、terminal を待たない。Invalidation では店・レシピ・材料定義の送信件数はすべて 0 とし、入場時に受信したカタログを保持する。欠損、重複、入れ子の bundle は以前の表示と pending を保持し、明示的な再接続と完全な Admission で復旧する。

Begin/End の 2 番目の field は文字列 batch ID ではなく `long BatchSequence` である。各 peer と接続 generation は 1 から連番で受け入れ、完全に一致した End の検証成功時だけ次の値へ進む。`BatchSequence` は `long.MaxValue` を含む。最終番号の End は加算せず generation を exhausted にする。command は対応 terminal の確定後に attempt を退役する。invalidation は End の一括反映後も Gateway が最終 ACK を処理して current peer を切断するまで attempt と接続を保持し、その server disconnect でだけ退役する。exhausted 中の command、Begin、state は peer を切断せず拒否し、server disconnect 後の明示的な再接続 Admission が sequence 1 から開始する。Begin は stage や packet budget を作る前に kind、null 安全な operation、sequence、revision、mask、12個の固定 count、command の pending metadata を検証する。current peer の不正 header、余分な packet、未宣言 packet、未完了 batch、batch 外 state、または不正 scalar は recovery latch になるが、old peer は current state に触れず return する。GatherResult と QuestReward は v2 canonical bundle に含めない。

Command bundle は差分件数ではなく対象 domain の全 state を含む。mask の対象は Inventory 24、Equipment 3、Wallet 1、Status 1、Quest 3 と Objective 4、Skill 10 と Loadout 6、Compendium 18 の固定件数であり、対象外および static catalog は 0 件である。runtime commit の参加者は `ClientInventorySystem`、`ClientStatusSystem`、`ClientQuestSystem`、`ClientSkillSystem` の4種だけである。各 system は validation と clone を完了した replacement token を先に返し、Client は4 token がそろった後に concrete な非 virtual dispatch で field/reference assignment だけを連続して行う。任意の `IClientProgressStateStage` は runtime commit に参加できない。全 swap の後に state event を発火し、listener の例外では新しい snapshot と pending を保持したまま success を確定せず recovery latch へ移る。

EditMode の `ClientUdpReconnectAcceptanceTests.RealUdpReconnect_ReplaysFrozenCommandOnceAndClearsOnlyAfterRecordedTerminal` は LiteNetLib の loopback Gateway と実 Client を接続する。完全 admission bundle を 2 回受信した後、通常の inventory API が送った frozen control bytes を比較し、切断・再接続で Hello2 が 2 回だけ届き、同一 bytes が再送され、recorded replay terminal の到着まで pending が残ることを確認する。

## 実通信の受入確認

- `RealUdpCommandMatrix_UsesNormalApisAndCommitsOnlyAfterRecordedTerminal`: 14 種類の通常 API を実 UDP で送受信し、payload・key・revision と、状態イベントが操作完了より先になることを確認する。
- `RealUdpReconnect_DifferentAcceptedSessionDoesNotReplayOldPendingBytes`: 異なる認証セッションへの古い pending の再送を拒否する。
- `RealUdpInvalidation_AtomicallyCommitsMutableFullStateWithoutTerminal`: End 前の表示不変、End 後の一括反映、カタログ 17 件とレシピ 5 件の保持を確認する。
- `RealUdpInvalidation_OldRecordedTerminalClearsPendingWithoutRollingBack` と `RealUdpInvalidation_FutureRecordedTerminalWithoutBundleLatchesAndKeepsPending`: 古い結果の再取得と、bundle がない新しい結果の拒否を区別する。
- `RealUdpMalformedCommandBatch_PreservesLiveStateAndRecoversOnExplicitReconnect`: 入れ子、未完了、重複の 3 ケースで表示と pending を保持し、再接続で復旧する。新しい接続に対する古い peer の terminal の無効性も確認する。
- `RealUdpProgressRequestBoundary_RejectsAllOperationTypeAndScalarFailuresBeforePendingOrSend`: 接続済みの実 `TrySendProgressCommand` で 14 operation の型違いと scalar/UTF-8 境界を拒否し、pending と UDP 送信が 0 件であることを確認する。
- `HeaderAdmission_ThreeKindsAndEveryCommandOperationUseRuntimeExactCounts`、`HeaderAdmission_EveryCommandOffByOneAndNonTargetCountLatchesBeforeConcreteStageAllocation`、`BatchSequenceMaximum_*`: 4実 system の Begin/End 経路で 3 kind、Craft/Gather の両マスク、固定count、最終commandのterminal retireと最終invalidationのGateway ACK peer保持・server disconnect後readmissionを確認する。

この追加後の作者検証は実通信 focused 9/9、EditMode 全体 539/539 成功。Begin/End の 20 フィールドの型と宣言順は Gateway 側と読み取り照合済み。ただし、この worktree の backend には Gateway 側の追加が未統合のため、新しい 2 型の packet parity は統合先での確認を必須とする。独立レビューと統合後検証を終えるまでは全体完了を示さない。
