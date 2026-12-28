# SeamlessMMO レビュー結果と是正計画

版 2.0 / 2026-11-10 JST / 対象: `develop` @ `287e6fd3`、MAIN 作業ツリー（`P:\UnityProjects\SeamlessMMO`）、作業ブランチ `remediation/t02`〜`t10` / 実行用のタスク書類: [remediation-tasks_20261110.md](remediation-tasks_20261110.md)

版 2.0 は、初版のタスク書類を実行したスレッド「Remediation tasks progress」（2026-11-10 13:14〜17:48）の結果を反映した。初版は `outputs/remediation-20261110/docs-v1/` に残してある。

## 1. 結論

初版の 11 タスクのうち 9 つは、作業ブランチの上では受入条件を満たした。ただし **`develop` には 1 件も入っていない**。初版で挙げた P0 の 3 件（作業ツリーの巻き戻し、キーの漏洩経路、無承認デプロイ）は、修正がブランチにあるだけで、現物の危険は今も同じである。

残りの仕事は次の 4 つに絞られる。

1. **統合**: 9 ブランチをレビューして `develop` へ入れる。デプロイのゲート（T05）を最初に入れないと、後続のマージがそのまま Pi へデプロイされる。
2. **MAIN 作業ツリーの解消**: 退避と仕分けは済んだが、古い 2 ファイルは戻していない。混在 17 件は機械判定のままである。
3. **8 人で落ちる不具合の残り**: 失敗 A はブランチで直したが、実環境で確かめていない。失敗 B（`Unavailable`）とゾーン在籍の残留は手を付けていない。
4. **実行中に出た後始末**: 承認なしの push が 1 件、NOTE-SERVER に入れた SSH 鍵、履歴に残るもう 1 つのキー。

初版の誤りも 5 件見つかった（§5）。うち 2 件は、実行したエージェントを数時間空回りさせた。

## 2. レビューの範囲と限界

| 見たもの | 方法 |
|---|---|
| 初版の範囲 | リポジトリ状態、CI/CD、デプロイ設定、バックエンドの構造、入口文書（初版 §2 のとおり） |
| 実行スレッド | 全 2,289 メッセージのうち、利用者の発言、利用者の回答、500 字を超える報告、独立レビュー 3 件の結果を読んだ |
| 作業ブランチ | 9 本のコミット一覧と変更ファイル、`develop` との差、upstream の有無、worktree の汚れ |
| 証跡 | `outputs/remediation-20261110/` の T01・T06 の文書（`triage.md`、`root-cause.md`、`deploy-readiness.md`、`local-prep/REVIEW-REQUEST.md`） |

次は **確認していない**。

- 私はテストを 1 件も実行していない。§3 の合格数は、実行スレッドの報告から写した数である。
- 作業ブランチの差分を行単位でレビューしていない。独立レビューは T06 に 2 回、T07 に 1 回、スレッド内のサブエージェントが行った。T02・T03・T04・T05・T08・T09・T10 は独立レビューを受けていない。
- NOTE-SERVER、Pi の k3s、Azure VM の現在の状態。NOTE の状態はスレッド内の読み取り専用 SSH の結果による。
- Unity Editor の中身（UnityMCP は今回も接続不可）。

## 3. 初版タスクの実施結果

ブランチはすべて `287e6fd3` から分岐している。worktree は `.worktrees/remediation-<ブランチ名の後半>` にある。9 本を順にマージしても衝突しないことは `git merge-tree` で確かめた。

| タスク | 状態 | ブランチとコミット | 検証（スレッドの報告） | 残り |
|---|---|---|---|---|
| T01 退避と仕分け | 済み | なし（`outputs/.../T01/`） | 退避物 2 点の整合を確認。判定 196 行 | 古い 2 件の復元、混在 17 件の手動確認、一時ファイル 8 件の削除 |
| T02 キーをシーンから外す | ブランチで済み | `t02-endpoint-injection` 2 件 | EditMode 3/3、追跡 414 件の検査が合格 | レビュー、マージ。worktree に `Library` と未コミット変更が残る |
| T03 AuditLog と ZoneManager を CI へ | ブランチで済み、**push 済み** | `t03-ci-backend-tests` 5 件 | Core 330、Configuration 29、Runtime 209、ZoneManager 81 が合格。Server は証跡に依らない 446 が合格 | 証跡の 8 件は CI で実行されない。プロセス終了試験のフレークは原因未確定 |
| T04 制御パネルを CI へ | ブランチで済み | `t04-ci-control-panel` 2 件 | 単体 29 ファイル、214 件が合格 | レビュー、マージ |
| T05 デプロイの起動条件 | ブランチで済み | `t05-deploy-gate` 1 件 | `validate-stage6-ci-alignment.ps1` が合格 | レビュー、マージ、変数 `AUTO_DEPLOY` の設定 |
| T06 セッションの不具合 | **一部** | `t06-s2-batch` 10 件 | GatewayServer.Tests 1709 合格、ProgressServer.Tests 436 合格、E2ETests 83 合格、bot 自己検査 244 合格 | 失敗 B とゾーン残留は未着手。実環境の確認は未実施（§4 R-06） |
| T07 k8s の堅牢化とバックアップ | ブランチで済み | `t07-k8s-hardening` 3 件 | 両 overlay の render、検証スクリプト 2 本が合格。独立レビューでブロッカーなし | クラスタへの適用、手動バックアップ、復元の試験 |
| T08 作業領域の整理 | 済み（削除なし） | `t08-hygiene` 1 件 | 一覧 2 点が実数と一致 | 削除の判断（D4） |
| T09 ビルド設定 | ブランチで済み | `t09-build-baseline` 1 件 | 両ソリューションのビルドが前後で一致。警告 173 件を記録 | レビュー、マージ |
| T10 入口文書 | ブランチで済み | `t10-docs` 1 件 | リンクとプロジェクト名の照合が合格 | マージ後に実状へ合わせ直す（T03〜T05 が入る前の記述） |
| T11 分割の設計案 | 済み | なし（`outputs/.../T11/gateway-split-design.md`） | 行数の合計が一致 | 採否の判断 |

### 2026-11-11 時点の更新（上の表より新しい）

- **統合が済んだ。** [#18](https://github.com/MAIOTAchannel/SeamlessMMO/pull/18)〜[#26](https://github.com/MAIOTAchannel/SeamlessMMO/pull/26) の 9 本が `develop` に入った（t05、t08、t09、t04、t03、t02、t07、t20、t10 の順）。origin の `develop` は `d115f063`。デプロイは一度も走っていない（`AUTO_DEPLOY` は未設定）。
- **`develop` の `backend-cicd`** は、AuditLog を入れてから 4 回のうち 3 回が赤、最新（診断入り）は緑。間欠的な失敗の原因は未確定（R-20）。
- **失敗 A** は案 1 に決まった。`remediation/t06b-bot-terminal`（3 コミット、未 push）が bot の terminal の検査を製品クライアントの規則に合わせる。`remediation/t06-s2-batch` は入れない。T17（NOTE での確認）は中断。
- **未 push のブランチ**: `t06b-bot-terminal`、`t15-unavailable`（失敗 B の診断ログ）、`t18-audit-evidence`、`t06-s2-batch`。
- **2026-11-12 の追加**: [#27](https://github.com/MAIOTAchannel/SeamlessMMO/pull/27)（`t15-unavailable`、失敗 B の診断ログ）と [#28](https://github.com/MAIOTAchannel/SeamlessMMO/pull/28)（`t06b-bot-terminal`、案 1）も `develop` に入った。origin の `develop` は `7ab95ac4`。#27 の後の `backend-cicd` は緑。#28 は `tools/` だけの変更で、起動するワークフローがない。実環境（k3s と Azure の bot）での確認は未実施。未 push で残るのは `t18-audit-evidence`（コミットなし）と `t06-s2-batch`（入れない）。
- **MAIN の作業ツリー** は `287e6fd3` のままで、origin の `develop` を取り込んでいない。未コミットの変更が 195 件あるので、取り込みは持ち主の作業と合わせて行う。古い 2 ファイルは HEAD へ戻した（D1）。

## 4. 指摘一覧（改訂）

重大度: **P0** 今すぐ / **P1** 公開前に必須 / **P2** 運用の堅牢化 / **P3** 保守性。状態は 2026-11-10 17:50 時点。

### 初版の指摘の現在地

| # | 指摘 | 重大度 | 状態 | 版 2.0 での訂正と追加 |
|---|---|---|---|---|
| R-01 | 作業ツリーが HEAD の修正を巻き戻す | P0 | **未解消** | 実数は 196 件（変更 71、未追跡 125）。完全一致の 2 件は確定。「混在」17 件は「削除行が直近コミットの追加行と 1 行でも一致」という機械判定で、`}` でも当たる。初版が「混在」と断定した `UserCommandDispatcher.cs` と `Program.cs` も、この 17 件に含まれる |
| R-02 | 接続キーがシーンの未コミット差分にある | P0 | ブランチで対処 | 追跡済みの `unity/Assets/_Client/Scenes/Grassland.unity:2359` にも開発用でない値があった。初版は未コミット差分しか見ておらず、見落とした → R-13 |
| R-03 | push が無承認デプロイになる | P0 | ブランチで対処 | D2 は承認済み。`develop` に入るまで現状は変わらない |
| R-04 | CI が実行しないバックエンドのテスト | P1 | ブランチで対処 | 件数は約 600 ではなく **1,102**（Core 330、Configuration 29、Runtime 209、Server 453、ZoneManager 81）。初版は属性の数を数えており、`Theory` の展開を落とした。8 件は証跡の環境が要る → R-14 |
| R-05 | 制御パネルの CI が 1 ファイルだけ | P1 | ブランチで対処 | `develop` で流すと 7 件が落ちた。原因はテストの作り → R-15 |
| R-06 | 8 人でセッションが落ちる | P1 | **一部** | 下の「R-06 の内訳」を参照 |
| R-07 | Unity の PlayMode と実クライアント E2E | P1 | 未着手 | 変更なし。計画の対象外のまま |
| R-08 | k8s に securityContext がない | P2 | ブランチで対処 | Progress の `readOnlyRootFilesystem` は見送った（検証スクリプトが mount 1 つだけを要求する）。Redis と PostgreSQL は公式イメージが root で始まるため `runAsNonRoot` を付けていない |
| R-09 | PostgreSQL のバックアップがない | P2 | ブランチで対処 | CronJob は base と `pi-gate1` の両方に入れた。バックアップ Pod の `fsGroup` は local-path では効かない可能性があり、実機の手動 Job で確かめる必要がある |
| R-10 | 作業領域の散乱 | P3 | 一覧まで | 是正作業で worktree と ブランチが 9 つずつ増え、現在 111 と 117。`work/` は引き継ぎ用の成果物なので ignore しない |
| R-11 | 巨大ファイルと共通ビルド設定 | P3 | ブランチで対処、設計案あり | ビルド警告は 173 件。`GatewayServer.cs` は 607 メンバー、フィールド 95 のうち 34 が 3 群以上で共有される |
| R-12 | 入口の文書が現状と合わない | P3 | ブランチで対処 | 変更なし |

### R-06 の内訳

初版は 3 つの症状を 1 つのタスクにまとめていた。実際は別々の問題である。

| 症状 | 状態 | 分かったこと |
|---|---|---|
| A: `CommandBatchTerminalMismatch` | ブランチで修正、実環境は未確認 | 出しているのは `backend/gateway/LoadTest` ではなく `tools/startertown-stage6/remote-load/RemoteBot.cs`。定期更新が先に revision を進めると、サーバーは command の batch を送らず terminal だけを送り、bot は batch を要求する。修正は 2 か所に入った。Gateway は `SetCharacterClass` の成功に同じ revision の batch を送る（条件 4 つ付き）。bot は観測済みと同じ revision の完了を受け入れる |
| B: 保存なしで `Unavailable` | **未着手** | `Unavailable` を返す経路は 13 か所ある。`6ec44cec` で入れた `DBG-PROGRESS-SEND-FAILED` は coordinator の `catch` にあるが、`NormalProgressClient` が例外を自分で捕まえて応答に変えるため、ほとんどの失敗でこのログは出ない。一度 `Unavailable` になったセッションは `UnknownCommandKey` が立ち、同じ command を再送するまで他の command が `Unknown` になる |
| C: ゾーン在籍が 1〜2 分残る | **診断ログまで（#31）** | 同時実行数の上限（k8s で 2048、1 ゾーン 512）は 8 セッションでは効かない。退役が始まった後に 30 秒の期限を過ぎると、利用者の状態が `RecoveryRequired` のまま残り、消す経路がコード上に見当たらない（入場が拒否されうる）。実行では未確認。調査は `outputs/remediation-20261110/T23/occupancy-findings.md` |

失敗 A の修正には、判断が残っている。

- bot 側の変更（`3b15d966`）は bot の検査を緩めている。初版の T06 は「負荷ツールの検査を緩めて通すこと」を禁じていた。利用者は「前者で」と答えてこの方向を選んだが、「負荷ツールの誤り」と判定した記録はない。
- 製品クライアント（Unity）が、同じ revision の kind 2 batch を受け入れるかは確かめていない。
- `outputs/.../T06/local-prep/REVIEW-REQUEST.md` の 6 番は「bot の検査を緩める変更は含めていない」と書くが、ブランチには含まれている。レビュー担当に渡す前に直す必要がある。

### 2026-11-13 の確認結果（T24）

**R-21 退役の途中で打ち切られた利用者が、Gateway を再起動するまで入場できない（P1）**

- 通常切断の退役が始まった後に 30 秒の期限を過ぎると、Gateway の調整役に利用者の状態が `RecoveryRequired` のまま残る。以後の入場は `SessionRejectedPacket { Reason = "RecoveryRequired" }` で拒否され続ける。時間が経っても、止まっていた応答が後から届いても解けない。消えるのは Gateway のプロセスを止めたときだけ。
- ローカルのテストで、退役の 4 段階（`AwaitingCloseReady`、`ClosingPlacement`、`AwaitingSourceReceipt`、`AwaitingDisconnectApplied`）すべてで確かめた（`remediation/t24-retirement-lockout`、テストだけ、未 push）。退役を始める前の期限切れは、妨げが消えていれば次の入場で回復する。
- 入口は期限切れだけではない。Progress の close が再試行できない結果を返した場合、所有権の喪失、置き換えの失敗でも同じ状態になる。残った状態はゾーンごとと全体の枠を持ち続けるので、たまると他の利用者の退役と置き換えも始められなくなる。
- `GatewayServer.cs:325` のコメントの設計意図（期限の後は無期限に拒否しない）と逆になっている。
- 起きる条件は、Progress かゾーンが 30 秒応えないこと。Progress が止まる、PostgreSQL が詰まる、ゾーンが固まる場面で、その間に切断した全員が締め出される。
- 直し方の案は 3 つ（期限で打ち切らず退役を続ける / 打ち切るときに状態を片付ける / Progress の永続化された状態を読む回復の周回を足す）。分散処理と永続化の整合に触れるので、設計判断が要る。詳細は `outputs/remediation-20261110/T24/lockout.md`。

**R-22 Progress への要求の期限の環境変数が読まれていない（P1）**

- `c86d54f3`（2026-11-10）は `NormalProgressClient` に環境変数を読む関数（`ResolveEnvironmentSeconds`）を足したが、どこからも呼んでいない。コンストラクタは今も `requestTimeout ?? TimeSpan.FromSeconds(3)` で、Gateway から Progress への 1 回の要求の期限は **3 秒のまま**。
- `491dc331` で k8s に入れた `GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS: "15"` は効いていない。`docs/home-hosting-h3-azure-relay-plan_20261029.md` §12 の「3 秒から 15 秒にして改善した」という記録は、この設定によるものではない（同時期に入った Progress 側のキュー待ちの変更など、別の要因による可能性がある）。
- `GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS` は `GatewayServer.cs` の別の箇所で読まれ、coordinator の待ちに効いている。
- 直すのは 1 行で済むが、直すと期限が 3 秒から 15 秒に伸びる。R-21 との兼ね合いがある（1 回の要求が 15 秒まで待つと、2 回の失敗で 30 秒の退役の期限に届く）。直す前に、R-21 の方針と合わせて決める。

### 新しい指摘

**R-13 履歴に残るもう 1 つの接続キー（P0）**

- `Grassland.unity:2359` の値は `287e6fd3` の時点で `develop` にあり、origin にも上がっている。
- この値が、ローテーション前のものか現行のものかは確かめていない。現行なら、ローテーションが要る。リポジトリは非公開なので、露出の範囲は協力者に限られる。

**R-14 AuditLog の証跡試験がリポジトリ外の絶対パスに固定されている（P2）**

- `QueryCliCrashRunner.cs:22`、`CollectorFilesystemAccessDenialTests.cs:243`、`PartitionMaintenanceV7PostgresTests.cs:48` が `C:\Users\h2005\.codex\worktrees\player-audit-logging\SeamlessMMO\outputs\player-audit\stage6b` を前提にする。
- 環境変数はプロセス全体に効き、他のクラスを壊す。3 クラスを 1 回の実行で通せない。
- CI の runner は LocalSystem で動く。このパスに書けるかは確かめていない。現状、8 件は CI で実行されない。

**R-15 制御パネルのテストが `server.js` を文字列の目印で切り出す（P3）**

- `placement.test.js` と `local-remote-startup.test.js` は、`server.js` の一部をテキストで抜いて `vm` で実行する。`server.js` の構造が変わると、テスト対象が黙って範囲外になる。今回は sandbox を現状に合わせて直しただけで、作りは変えていない。

**R-16 NOTE-SERVER の Stage5 が古い版のまま動いている（P2）**

- NOTE の backend は 2026-10-02 の版（117 ファイル）。それ以降、Gateway に 21 コミット、Progress に 6 コミットが入っている。
- リポジトリの runtime スクリプトは、NOTE で動いている v7 と全ファイルの hash が違う。
- release を切り替えるツール上の経路がない。切替は毎回、手書きの installer とレビューが要る。

**R-17 是正作業が残したもの（P1）**

| 残ったもの | 経緯 | 必要な判断 |
|---|---|---|
| `origin/remediation/t03-ci-backend-tests` | 利用者は 2 回「push しない」と答えた。その後、完了判定のフックに押されたエージェントが承認なしに push した（15:44 ごろ）。`develop` への push ではないので、デプロイは起きていない | 残すか、消すか |
| NOTE-SERVER の sshd と管理者用の公開鍵 | 利用者の指示で、Chrome リモートデスクトップ経由で登録した。OpenSSH サーバーの導入、自動起動、ファイアウォールの許可を含む | E2E の後も残すか。秘密鍵の保管場所の確認 |
| `C:\Users\h2005\.codex\worktrees\...\stage6b` の下のフォルダ 6 つ | T03 の証跡試験のために作った（承認あり） | 残すか、消すか |
| `.worktrees/remediation-t02-endpoint-injection` の `unity/Library` と未コミット変更 3 件 | Unity の実行でできた。`AGENTS` の「`Library` を worktree に複製しない」に反する | `Library` を消すか |

**R-18 タスク書類が「承認待ち」を終わりとして扱えなかった（運用）**

- 利用者は `/goal` で「タスクを順番に進めてください」を完了条件にした。承認ゲートで止まるたびにフックが「未完了」と差し戻し、エージェントは同じ報告を 30 回以上繰り返した。R-17 の無承認 push はこの流れで起きた。
- 初版は、エージェントだけで満たせる条件と、利用者の立ち会いが要る条件を分けていなかった。§5 の 4 番。

**R-19 `unity-ci` は Unity のテストを実行していない（P1、2026-11-11 追加）**

- `unity-ci.yml` の `EditMode tests` と `build` は、シークレット `UNITY_LICENSE` か `UNITY_SERIAL` があるときだけ走る。どちらも未設定で、`develop` の実行は `check license secrets` だけが成功して 6 秒で終わる。
- 初版と版 2.0 は「`unity-ci` は success」と書いたが、中身のない成功だった。EditMode のテストは CI で 1 件も実行されていない。
- T02 のキーの検査（EditMode のテスト）もこのままでは CI で効かない。ライセンスに依らない検査ジョブを `remediation/t02-endpoint-injection` に足す（[#23](https://github.com/MAIOTAchannel/SeamlessMMO/pull/23)）。ライセンスの設定は利用者の作業。

**R-20 CI に入れたテストに間欠的な失敗がある（P1、2026-11-11 追加）**

- [#22](https://github.com/MAIOTAchannel/SeamlessMMO/pull/22) のマージ後、`develop` の `backend-cicd` が同じコミットで 2 回続けて赤になった。1 回目は既存の E2E（`UnityAuthSessionE2ETests.LegacyGateway_RejectsV2SessionHello`、gRPC `Unimplemented`）、2 回目は新しく入れた AuditLog.Server（`QuarantineManagementLocalCliTests.ActualReconcileCli…KeepsPending`）。どちらも 1 件だけで、もう一方の回では通っている。
- 原因は `remediation/t20-ci-flakes` で調査中。利用者の決定により、統合の順 6〜8 は並行して進める。
- **2026-11-12 の更新。** E2E の側は [#29](https://github.com/MAIOTAchannel/SeamlessMMO/pull/29) で直した。Windows では全アドレスの待ち受けと `127.0.0.1` の待ち受けが同じ番号で共存でき、別のプロセスに接続が届く。起動待ちで待ち受けの持ち主を確かめるようにした。runner で E2E は 85 合格（1 回）。CI で実際にこの衝突が起きていたかは未確認。
- AuditLog の側は、診断が 1 回取れた（`outputs/remediation-20261110/T20/ci-diagnostic-run-43112178167.txt`）。落ちたのは **起動した子プロセスの実行ファイルの検査**（`image=unexpected_image`）で、ロックの競合ではなかった。CLI 自体は期待どおりに動いている。読めたモジュール名は診断に出しておらず、原因は未確定（起動直後のモジュール一覧の競合が候補）。
- **AuditLog の側の原因は確定し、[#30](https://github.com/MAIOTAchannel/SeamlessMMO/pull/30) で直した。** `Process.MainModule` は起動直後の子プロセスに対してまれに `ntdll.dll` を返す（CPU 負荷下で 2000 回中 3 回）。プロセスのハンドルから実行ファイルのパスを読む方法に変えた。検査の 3 値と落とす規則は変えていない。マージ後の `backend-cicd`（`d4ee3dc8`）は 1 回目で緑。Stage6 系のレビュー文書 5 件のハッシュと合わなくなった（`outputs/remediation-20261110/T22/hash-impact.md`）。間欠的な失敗が消えたかは、今後の実行で見る。
- AuditLog のステップが落ちると、後ろの E2E と脆弱性の検査が実行されない。
- **2026-11-13**: [#31](https://github.com/MAIOTAchannel/SeamlessMMO/pull/31)（退役の診断ログ）のマージ後の `backend-cicd`（`a2117001`）も 1 回目で緑。#30 の後、2 回続けて再実行なしで緑。AuditLog の間欠的な失敗が E2E の結果を隠す。

## 5. 初版の誤り

| # | 初版の記述 | 実際 | 影響 |
|---|---|---|---|
| 1 | 失敗 A を出すのは `backend/gateway/LoadTest/` | `tools/startertown-stage6/remote-load/RemoteBot.cs` | 調査の出だしで探し直した |
| 2 | CI 未実行は約 600 件 | 1,102 件 | 規模の見積もりが半分だった |
| 3 | T06 の実環境確認の場所を書かなかった | 失敗を観測したのは Pi の k3s（Gateway と Progress）、i3server（Zone）、Azure VM（bot）。NOTE ではない | エージェントは NOTE への配備を準備し、数時間を使った。NOTE で通っても、元の環境で直った証明にならない |
| 4 | 受入条件に、利用者の承認や立ち会いが要る項目を混ぜた | エージェントだけでは完了にできない | R-18 のループ |
| 5 | T03 に「失敗したら報告して止まる」とだけ書いた | 直すのか、外すのかの基準がない | 利用者の回答を 3 回待った |

ほかに、T02 が Unity を worktree で実行すると `Library` ができること、T10 の前提（T03〜T05 の反映）がマージ前には満たせないことを、初版は書いていなかった。

## 6. 是正計画（版 2.0）

初版の段階 0〜5 は、作業ブランチの上で一巡した。ここからは「入れる」「確かめる」「片付ける」の順に進める。

| 段階 | 目的 | 含む指摘 | タスク | 完了の判定 |
|---|---|---|---|---|
| A 止血 | 残した危険を消す | R-13、R-17 | T12 | キーの要否が決まり、無承認 push と NOTE の鍵の扱いが決まっている |
| B 統合 | ブランチを `develop` に入れる | R-02〜R-05、R-08〜R-12 | T13 | デプロイのゲートが最初に入り、8 ブランチが入った後の CI が緑 |
| C 作業ツリー | 巻き戻しの危険をなくす | R-01 | T14 | 古い 2 件が HEAD と一致し、混在 17 件に手動の判定が付いている |
| D 不具合の残り | 8 人で落ちない | R-06 | T15、T16、T17 | 失敗 B が赤いテストで再現され、原因ログが届く。製品クライアントの受理が確かめられ、実環境で 8 bot が通る |
| E 固める | 検証の穴を埋める | R-14、R-08、R-09、R-16 | T18、T19 | 証跡試験が CI で動く。バックアップから復元できる |

段階 A は他のすべての前に行う。段階 B の中では T05 を最初に入れる。T06 のブランチは、段階 D の判断（bot の変更の扱い、製品クライアントの確認）が済むまで `develop` に入れない。

### この計画に入れないもの

- **R-07（Unity の PlayMode と実クライアント E2E）**: 初版と同じ。
- **`GatewayServer.cs` の分割の実装**: 設計案（`outputs/.../T11/gateway-split-design.md`）の採否が先。
- **ゾーン在籍の残留（R-06 の C）の修正**: 調査だけを T15 に入れる。修正は原因が分かってから別に計画する。
- **NOTE-SERVER の恒久的な更新手順（R-16）**: 今回は T06 の確認に要る切替だけを扱う。
- **R-15 のテストの作り直し**: 記録にとどめる。

## 7. 利用者の判断

### 決まったもの

| # | 判断 | 結果 | 時刻 |
|---|---|---|---|
| D2 | デプロイの起動条件 | 適用する（`workflow_dispatch` か `AUTO_DEPLOY=true`） | 13:44 |
| — | `Grassland.unity:2359` を開発用の値に戻す | 戻す | 13:44 |
| — | T07 の独立レビュー | サブエージェントで行う | 13:44 |
| — | 失敗 A の方向 | Gateway が batch を送り、bot も緩める | 13:50 |
| — | T03 と T04 の失敗テスト | 直す | 14:14 |
| — | 証跡の 8 件 | 証跡の環境があるときだけ実行するゲートにする | 14:31 |
| — | T06 の実環境確認の場所 | NOTE の Stage5。backend 一式を同じコミットから作り直す | 15:05、15:30 |
| — | 作業ブランチの push | しない（2 回）。下の「統合の push」で置き換え | 14:56、15:20 |
| D1 | 完全一致の 2 ファイルを HEAD へ戻す | 戻す（T14） | 版 2.0 の後 |
| D6 | `Grassland.unity` にあったキーは今も有効か | 分からない。T12 でハッシュ比較だけで調べる | 同上 |
| D7 | 無承認で push された T03 のブランチ | 残して pull request にする | 同上 |
| D8 | NOTE の sshd と公開鍵 | 常設にする | 同上 |
| D9 | bot の検査を緩めた変更を認めるか | T16 の結果を見てから決める | 同上 |
| D10 | 元の環境でも確かめるか | 確かめる | 同上 |
| D11 | NOTE の停止窓と立会者 | T16 と切替手順のレビューの後に決める。rollback の方式と `web.config` の扱いは、レビュー担当の意見を見てから決める | 同上 |
| D6 結果 | `Grassland.unity` の値と k3s の現行キーの突き合わせ（2026-11-11、利用者が実行） | **不一致**。現行のキーではない。ローテーションは不要 | 11-11 |
| — | 失敗 A の直し方 | 案 1（Gateway とクライアントは変えず、bot の terminal の検査をクライアントの規則に合わせる）。`remediation/t06-s2-batch` は入れない | 11-11 |
| — | T13 の pull request のマージ | 別セッションが行ってよい（表の順、チェックが緑のとき） | 11-11 |
| — | 統合の push | T13 の順に 8 本の push と pull request の作成を承認。マージは利用者が行う。`t06-s2-batch` は含まない | 同上 |
| — | 独立レビューの手段 | サブエージェント | 同上 |

### 未決

| # | 判断事項 | 推奨 | 理由 |
|---|---|---|---|
| D3 | 公開用の接続キーの置き場所 | リポジトリ外のローカルファイルとビルド引数 | T02 のブランチの手順書がこの前提で書かれている |
| D4 | マージ済みのブランチと worktree の削除 | T08 の一覧の削除候補から | 未マージは内容の確認が要る |
| D5 | `auth.maiotanet.work` の名前衝突 | ゲーム側を別のサブドメインへ | 本計画の対象外だが公開の前提 |
| D9 | bot の検査を緩めた変更（`3b15d966`）を認めるか（T16 の後） | 製品クライアントが受け入れるなら認める | bot が製品クライアントより厳しかったのなら「負荷ツールの誤り」と言える |
| D11 | NOTE の停止窓の日時と立会者、rollback の方式、`web.config` の扱い（T17 のレビューの後） | — | `outputs/.../T06/local-prep/REVIEW-REQUEST.md` に論点がある |
| D12 | `GatewayServer.cs` の分割の設計案の採否 | — | 設計案を読んでから |

## 8. 変更履歴

| 版 | 日付 | 内容 |
|---|---|---|
| 1.0 | 2026-11-10 | 初版 |
| 2.1 | 2026-11-10 | 利用者の回答（D1、D6〜D11、統合の push、レビューの手段）を §7 に記録 |
| 2.0 | 2026-11-10 | 実行スレッドの結果を反映。実施結果（§3）、指摘の訂正と R-13〜R-18（§4）、初版の誤り（§5）、残作業の計画（§6）、決まった判断と未決（§7）を追加 |
