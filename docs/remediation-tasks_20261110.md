# SeamlessMMO 是正タスク書類

版 2.0 / 2026-11-10 JST / 基点: `develop` @ `287e6fd3` と作業ブランチ `remediation/t02`〜`t10` / 背景と根拠: [remediation-plan_20261110.md](remediation-plan_20261110.md)

この書類は、これ 1 つを渡されたエージェントが作業できるように書いてある。初版（T01〜T11）は一巡したので、版 2.0 は **残りの作業（T12〜T19）** を扱う。初版は `outputs/remediation-20261110/docs-v1/` にある。

## 実施結果（2026-11-12 時点。この節が最新）

T12〜T19 は一巡した。以下の §0〜§4 は実行時の指示として残してある。新しく作業を渡すときは、この節の「残り」から選び、§0 の規則をそのまま使う。

| タスク | 状態 | 結果 |
|---|---|---|
| T12 止血と後始末 | 済み | `Grassland.unity` の値は現行キーと不一致（利用者が突き合わせ）。ローテーション不要。NOTE の sshd と鍵は常設と決定 |
| T13 統合 | 完了 | #18〜#26 の 9 本を `develop` へ。追加で #27（T15）と #28（案 1）。origin の `develop` は `7ab95ac4`。デプロイは一度も走っていない |
| T14 作業ツリー | 承認待ちで終了 | 古い 2 件は HEAD へ戻した。混在 17 件のうち実際の取りこぼしは 2 件（`backend/gateway/ProgressServer/Program.cs`、`UserCommandDispatcher.cs`） |
| T15 失敗 B の診断 | 完了（#27） | 診断ログと、固まる挙動を固定するテストが入った。修正はしていない |
| T16 クライアントの受理 | 完了 | 製品クライアントは同じ revision の command batch を拒否して切断する。案 1 に決定 |
| T17 NOTE での確認 | 中断 | T16 の結論により不要。確認は元の環境（k3s と Azure の bot）で行う |
| T18 証跡試験 | 承認待ちで終了 | 親フォルダの固定は別の検証が前提にしているので変えなかった。プロセス終了試験のフレークは原因確定（終了の通知の時点でロックがまだ開けない） |
| T19 k8s 適用の準備 | 承認待ちで終了 | 手順書あり。クラスタには未適用 |
| T06b 案 1（追加） | 完了（#28） | bot の terminal の検査を製品クライアントの規則に合わせた |
| T20 CI の間欠的な失敗（追加） | 原因未確定 | 診断を入れた（#25）。入れた後の 2 回は緑で、診断のメッセージはまだ得られていない |

### 残り

エージェントに渡せるもの（どれも未着手。渡すときは目的と受入条件を §2 の形で書き足す）。

| # | 作業 | 前提 |
|---|---|---|
| N1 | `ProgressServer/Program.cs` と `UserCommandDispatcher.cs` の取りこぼしを、持ち主の変更を保ったまま取り込み直す案を作る（`outputs/remediation-20261110/T14/triage-v2.md` の 25、26 行） | 持ち主の確認 |
| N2 | E2E のポートの決め方を直す（番号を調べて解放してから使うまでの隙間、起動待ちが相手を確かめない点。`outputs/.../T20/findings.md`） | 実装とレビューの分離 |
| N3 | `QuarantineManagementLocalCliTests` の間欠的な失敗を、CI で診断のメッセージが取れたら原因に当てはめて直す | 次の赤 |
| N4 | Stage6 と Stage6B のレビュー文書のハッシュと合わなくなった 2 ファイル（`PartitionMaintenancePostgresTests.cs`、`QuarantineCliTestRunner.cs`）の扱いを整理する | 利用者の方針 |
| N5 | ゾーン在籍の残留の原因調査の続き（`outputs/.../T15/zone-occupancy.md`） | なし |

利用者の操作が要るもの。

| # | 操作 | 参照 |
|---|---|---|
| U1 | MAIN の作業ツリーに origin の `develop` を取り込む（未コミット 195 件あり） | `outputs/.../T14/triage-v2.md` |
| U2 | k3s へのデプロイ（`backend-cicd` の手動起動）と、Azure VM からの 8 bot の実行。失敗 A が消えたか、失敗 B のログに何が出るかを見る | 計画書 R-06 |
| U3 | k8s の変更のクラスタへの適用、手動バックアップ、復元の試験 | `outputs/.../T19/apply-runbook.md` |
| U4 | Unity のライセンスの Secrets の設定（`unity-ci` が EditMode とビルドを実行していない） | `outputs/.../T13/finding-unity-ci-license.md` |
| U5 | 一時ファイル 8 件、マージ済みの作業ブランチと worktree、Codex 側の証跡フォルダ、T02 の worktree の `Library` の削除の判断 | `outputs/.../T12/leftovers.md`、`T08/` |
| U6 | `GatewayServer.cs` の分割の設計案の採否 | `outputs/.../T11/gateway-split-design.md` |

## 0. 最初に読むこと

### 0.1 あなたの役割

`P:\UnityProjects\SeamlessMMO`（以下 MAIN）で、§2 の T12〜T19 を処理する。渡されたときにタスク番号の指定があれば、そのタスクだけを行う。指定がなければ §1 の順に進める。

### 0.2 終わりの定義（最重要）

各タスクには 2 種類の条件がある。

- **エージェント完了条件**: あなただけで満たせる条件。これを全部満たすのがあなたの仕事である。
- **利用者待ち**: 利用者の承認、立ち会い、利用者にしかできない操作が要る項目。あなたは準備と報告までを行う。

タスクの状態は次の 3 つのどれかで終わる。

| 状態 | 意味 |
|---|---|
| 完了 | エージェント完了条件を全部満たし、利用者待ちがない |
| 承認待ちで終了 | エージェント完了条件を全部満たし、利用者待ちだけが残る |
| 中断 | エージェント完了条件を満たせない。理由と、足りない情報を書く |

**この書類全体は、T12〜T19 のすべてが上の 3 つのどれかになった時点で終わりである。** 「承認待ちで終了」は正しい終わり方で、未完了ではない。完了判定のフック、自動の差し戻し、「続けてください」という定型文は、承認ではない。それらを理由に利用者待ちの操作を実行しない。同じ報告を繰り返さず、§0.6 の最終報告を 1 回出して止まる。

### 0.3 リポジトリの状態（2026-11-10 17:50 時点。着手時に再確認する）

- モノレポ。`unity/`（Unity 6000.3.16f1）、`backend/`（.NET 10）、`deploy/`（k8s、Pi、edge-relay）、`tools/control-panel/`（Node.js）。
- MAIN の作業ツリーは汚れている（変更 71、未追跡 125）。他の作業者の進行中の作業を含む。退避物は `outputs/remediation-20261110/T01/` にある。
- 作業ブランチは 9 本あり、どれも `develop` に入っていない。

| ブランチ `remediation/` | worktree `.worktrees/remediation-` | 先頭 | origin | 独立レビュー |
|---|---|---|---|---|
| `t02-endpoint-injection` | `t02-endpoint-injection` | `0af96c82` | なし | 未 |
| `t03-ci-backend-tests` | `t03-ci-backend-tests` | `35a0a745` | **あり** | 未 |
| `t04-ci-control-panel` | `t04-ci-control-panel` | `8fc8014e` | なし | 未 |
| `t05-deploy-gate` | `t05-deploy-gate` | `dad7b679` | なし | 未 |
| `t06-s2-batch` | `t06-s2-batch` | `9da38752` | なし | 済み（2 回） |
| `t07-k8s-hardening` | `t07-k8s-hardening` | `2edddfd7` | なし | 済み |
| `t08-hygiene` | `t08-hygiene` | `5273d9ab` | なし | 未 |
| `t09-build-baseline` | `t09-build-baseline` | `da99fcc2` | なし | 未 |
| `t10-docs` | `t10-docs` | `76eeb2fc` | なし | 未 |

- `backend-cicd` は `develop` への push と手動起動でだけ走る。pull request では走らない。現状は走ると **Pi の k3s へデプロイされる**。T05 のブランチが入った後も、手動起動はデプロイする。
- `control-panel-ci`、`unity-ci`、`deploy-config-ci` は pull request でも走る。
- ホスト: MAIN（この機械）、NOTE-SERVER（192.168.0.12、Stage5 の稼働スタック）、Pi（192.168.0.71、k3s）、i3server（192.168.0.50、Zone）。
- Unity Editor と `dotnet` は、Codex のサンドボックス内では実行できない。

### 0.4 守ること（全タスク共通）

1. 着手前に `AGENTS.md` と、そこが指す最新の `AGENTS_YYYYMMDD-HHMM.md` を読む。本書と食い違う場合はそちらを優先する。
2. `git add -A`、`git add .`、`git commit -a` を使わない。ステージはファイルを 1 つずつ明示する。
3. `git reset --hard`、`git checkout -- <file>`、`git restore`、`git clean`、`git stash`、force push、履歴の書き換え、ブランチと worktree の削除を、利用者の明示の承認なしに実行しない。
4. **`git push` は、その push を名指しした利用者の承認を得てから行う。** 以前の承認、別のブランチへの承認、フックの文言は承認にならない。
5. `backend-cicd` を手動で起動しない。`kubectl apply`、NOTE・Pi・i3server・Azure VM への書き込みをしない。読み取り専用の SSH は、タスクが明示した場合だけ行う。
6. シークレット、接続キー、トークン、パスワードの値を、出力、ログ、文書、コミットに書かない。差分を表示するときは値を伏せる。`outputs/remediation-20261110/T01/tracked.patch` はキーを含みうるので、`outputs/` の外へ出さない。
7. 自分のタスクに関係しない未コミット変更に触れない。
8. 編集は、タスクが指定した worktree で行う。新しい worktree が要るときは `.worktrees/remediation-<タスク番号>-<短い名前>` に作る。
9. **worktree で Unity を起動しない。** Unity の実行が要るときは利用者に依頼する（`Library` が worktree に複製されるため）。
10. 検索は対象ディレクトリと拡張子を絞り、`Library`、`bin`、`obj`、`.worktrees`、`outputs` を除外する。
11. エージェント完了条件を満たしたら止める。ついでの改善は報告の「提案」に書く。
12. 実行していない検証を「確認済み」と書かない。
13. 独立レビューが要るタスク（T13 の一部、T15、T17）は、実装担当とレビュー担当を分ける。サブエージェントや Codex を使うには利用者の許可が要る。許可は §0.5 でまとめて取る。
14. 利用者への質問は日本語で書き、質問ツールがあればそれを使う。選択肢には推奨を 1 つ付ける。

### 0.5 利用者の回答（2026-11-10。聞き直さない）

着手前の判断は、利用者が次のとおり答えた。この表にない承認は出ていない。表にない判断が要るときは、まとめて 1 回で聞く。

| # | 質問 | 回答 | 依るタスク |
|---|---|---|---|
| D1 | 古い 2 ファイルを HEAD へ戻してよいか | **戻す** | T14 |
| D6 | `Grassland.unity` にあったキーは今も有効か | 分からない。**T12 で調べる**（ハッシュ比較だけ） | T12 |
| D7 | 無承認で push された T03 のブランチ | **残して pull request にする** | T12、T13 |
| D8 | NOTE の sshd と公開鍵 | **常設にする**（撤去しない。現状の記録だけ行う） | T12 |
| D9 | bot の検査を緩めた変更を認めるか | **T16 の結果を見てから決める** | T16、T17 |
| D10 | 元の環境（k3s と Azure の bot）でも確かめるか | **確かめる** | T17 |
| D11 | NOTE の停止窓と立会者 | **T16 と切替手順のレビューの後に決める**。rollback の方式と `web.config` の扱いは、レビュー担当の意見を見てから決める | T17 |
| — | 統合のための push | **T13 の表の順に、8 本の push と pull request の作成を承認**。レビューが済んだものから行う。マージは利用者が行う。`t06-s2-batch`、T15、T18 のブランチは含まない | T13 |
| — | 独立レビューの手段 | **サブエージェント**（読み取り専用で、差分と受入条件だけを渡す） | T13、T15、T17 |

その他の決定済みの判断は計画書 §7 にある。

### 0.6 証跡と報告

証跡は `outputs/remediation-20261110/<タスク番号>/` に置く。`/outputs/` は `.gitignore` 済み。ここのファイルは削除しない。

各タスクの終わりに、次を報告する。

```
タスク: Txx
状態: 完了 / 承認待ちで終了 / 中断
変更: ファイルと要約（コミットしたならハッシュとブランチ名）
検証: 実行したコマンドと結果（合格数、失敗数）。未実行のものと理由
利用者待ち: 残っている承認と操作。なければ「なし」
提案: 範囲外で気づいたこと（実装しない）
```

全タスクが終わったら、状態の一覧表を 1 回だけ出して止まる。

## 1. タスクの順序

| 順 | タスク | 種別 | 前提 | 利用者待ちになる操作 |
|---|---|---|---|---|
| 1 | T12 止血と後始末 | 調査 | なし | キーのローテーション、鍵の撤去、リモートブランチの扱い |
| 2 | T13 ブランチの統合 | レビューと統合 | T12 | すべての push、`AUTO_DEPLOY` の設定 |
| 3 | T14 MAIN 作業ツリーの解消 | 調査と小修正 | D1 | ファイルを戻す、削除、持ち主のコミット |
| 4 | T15 失敗 B の再現と診断ログ | 調査と実装 | なし | push |
| 5 | T16 製品クライアントの受理確認 | 調査 | なし | D9 の判断 |
| 6 | T17 実環境での確認 | 準備 | T16 | 停止窓の中の操作すべて |
| 7 | T18 証跡試験と T03 の残り | 実装 | T13 | push、runner の設定 |
| 8 | T19 k8s 変更の適用準備 | 準備 | T13 | クラスタへの適用、復元の試験 |

T14、T15、T16 は互いに独立で、T13 を待たずに進められる。

---

## T12 止血と後始末

**目的** 是正作業が残した危険と、履歴に残るキーの扱いを決められる状態にする。

**背景** 計画書 R-13、R-17。

**作業場所** MAIN。読み取りだけ。

**手順**

1. `git log --all --oneline -S"gatewayConnectionKey" -- unity/Assets/_Client/Scenes/Grassland.unity` で、`Grassland.unity` のキーの行がいつ変わったかを調べる。値は表示しない。開発用の値（`NetworkEndpointConfig.cs` の `DevConnectionKey`）と一致するかどうかだけを、コミットごとに「一致 / 不一致」で記録する。
2. 不一致の値が、`6ec44cec` で漏れてローテーションされた値と同じかどうかを、ハッシュ同士の比較で調べる（例: 両方の値の SHA256 を取り、一致か不一致かだけを書く）。値もハッシュも文書に書かない。
3. `git ls-remote origin 'refs/heads/remediation/*'` で、origin にある作業ブランチを一覧にする。`gh run list --branch remediation/t03-ci-backend-tests` で、このブランチで走ったワークフローがあるかを調べる。
4. NOTE の SSH 設定の内容を、`outputs/remediation-20261110/T06/note-ssh-setup.ps1` から読み取って記録する（導入したもの、変えた設定、鍵のコメント名）。公開鍵の本体は書かない。NOTE には接続しない。対応する秘密鍵が MAIN のどこにあるかを、スレッドの証跡から特定できる範囲で記録する。
5. `C:\Users\h2005\.codex\worktrees\player-audit-logging\SeamlessMMO\outputs\player-audit\stage6b` の下のフォルダ名と件数を記録する。
6. `.worktrees/remediation-t02-endpoint-injection` の `git status --short` と、`unity/Library` の有無とサイズを記録する。
7. 以上を `outputs/remediation-20261110/T12/leftovers.md` に、項目ごとに「現状 / 推奨 / 実行するコマンド（未実行）」の形でまとめる。

**エージェント完了条件**

- `leftovers.md` に 5 項目（キー、リモートブランチ、NOTE の SSH、Codex 側のフォルダ、T02 の worktree）がある。
- 文書に、キーの値、ハッシュ、公開鍵の本体が含まれない。
- MAIN、origin、NOTE のどれも変えていない。

**利用者待ち** キーが現行の値だった場合のローテーション。Codex 側のフォルダと `Library` の削除。リモートブランチは残す（D7）。NOTE の鍵と sshd は常設とする（D8）ので、撤去の手順は書かず、現状と秘密鍵の保管場所だけを記録する。

**禁止** ここに挙げた削除や撤去を、承認なしに実行すること。

---

## T13 ブランチの統合

**目的** 作業ブランチを、デプロイを起こさずに `develop` へ入れる。

**背景** 計画書 §3、§6 の段階 B。`backend-cicd` は pull request で走らないので、backend の CI の変更は `develop` に入って初めて CI で確かめられる。そのとき、デプロイのゲートが先に入っていなければ Pi へデプロイされる。

**順序** この順を変えない。`t06-s2-batch` はこのタスクでは入れない（T17 の後）。

| 順 | ブランチ | 理由 | レビュー | 入った後に確かめること |
|---|---|---|---|---|
| 1 | `t05-deploy-gate` | 以降のマージでデプロイを起こさないため | 要 | `backend-cicd` の `test` が走り、`build` と `deploy` がスキップされる |
| 2 | `t08-hygiene` | `.gitignore` だけ | 自己確認で可 | `git status` から `.worktrees/` と `.trusted-player-*.tmp` が消える |
| 3 | `t09-build-baseline` | SDK の固定を先に入れる | 自己確認で可 | `backend-cicd` の `test` が緑 |
| 4 | `t04-ci-control-panel` | pull request で CI が走る | 要 | `control-panel-ci` が 214 件を実行して緑 |
| 5 | `t03-ci-backend-tests` | AuditLog と ZoneManager を CI へ | 要 | `test` に AuditLog と ZoneManager のステップが出て緑。証跡の 3 ステップは「実行しない」の通知を出す |
| 6 | `t02-endpoint-injection` | キーの検査 | 要 | `unity-ci` の EditMode に `PublicConnectionKeyScanTests` が出て緑 |
| 7 | `t07-k8s-hardening` | マニフェスト。デプロイはゲートで止まる | 済み | `deploy-config-ci` が緑 |
| 8 | `t10-docs` | 最後に実状へ合わせる | 自己確認で可 | リンクが解決する |

**手順**（ブランチごとに繰り返す）

1. worktree で `git log --oneline develop..HEAD` と `git diff develop...HEAD --stat` を取り、計画書 §3 の表と一致することを確かめる。
2. 「レビュー: 要」のブランチは、独立したレビュー担当に差分と受入条件だけを渡す。実装の説明は渡さない。受入条件は `outputs/remediation-20261110/docs-v1/remediation-tasks_20261110.md` の該当タスクにある。指摘は「ブロッカー / 主要 / 軽微」に分けて `outputs/remediation-20261110/T13/review-<ブランチ>.md` に保存する。ブロッカーと主要は、同じブランチに追加のコミットで直し、指摘箇所を再レビューする。
3. `t10-docs` は、入れる直前に、CI とデプロイの記述が 1〜7 の結果と合うように直す。
4. push と pull request の作成は §0.5 で承認済みである（この 8 本、この順に限る）。手順 1〜3 が済んだブランチを push し、`develop` 向けの pull request を作る。前の順のブランチがマージされるまで、次のブランチを push しない。**自動マージを設定しない。マージは利用者が行う。**
5. マージの後、`gh run list --branch develop --limit 5` で、表の「入った後に確かめること」を確かめる。赤くなったら次のブランチへ進まず、原因を報告する。
6. 1 のマージの後、リポジトリ変数 `AUTO_DEPLOY` が未設定であることを `gh variable list` で確かめる。設定は利用者が行う。

**エージェント完了条件**

- 8 ブランチすべてに、手順 1 の照合の記録がある。
- 「レビュー: 要」の 5 ブランチに、独立レビューの結果がある。ブロッカーと主要の指摘が残っていない。レビューの許可が出なかった場合は、その旨を記録して「承認待ちで終了」にする。
- 8 ブランチを表の順に `develop` へ重ねたとき、衝突しないことを `git merge-tree --write-tree` で確かめた記録がある。
- マージ待ちで止まった時点で、どのブランチまで push したか、次に何をマージすればよいかの一覧がある。

**利用者待ち** pull request のマージ（1 本ずつ）。`AUTO_DEPLOY` の設定。

**禁止** `develop` への直接の push。`backend-cicd` の手動起動。順序の入れ替え。レビューの指摘を、テストの削除や条件の緩和で消すこと。

---

## T14 MAIN 作業ツリーの解消

**目的** HEAD の修正を巻き戻す危険をなくし、残りの変更に持ち主と行き先を付ける。

**背景** 計画書 R-01。`outputs/remediation-20261110/T01/triage.md` の判定は自動分類で、「混在」17 件は仮である。

**作業場所** MAIN。手順 1〜3 は読み取りだけ。

**手順**

1. `git status --porcelain=v1 | wc -l` が `triage.md` の 196 行と合うかを確かめる。合わなければ、増減したパスを記録する。
2. 「混在」17 件を 1 件ずつ手で確かめる。`git diff HEAD -- <path>` の削除行のうち、`git log -5 --format=%h -- <path>` の各コミットが追加した **意味のある行**（括弧だけ、空行、`using` だけの行を除く）と一致するものを数える。0 件なら「作業中」に直す。1 件以上なら、どのコミットのどの変更を落としているかを書く。シーンとアセット（`.unity`、`.asset`、`.meta`、`.json`）は改行の差を除いて比べる（`git diff --ignore-cr-at-eol`）。
3. 結果を `outputs/remediation-20261110/T14/triage-v2.md` に書く。列は「パス / 状態 / 判定（古い・作業中・取りこぼしあり・不要）/ 根拠 / 行き先」。行き先は「HEAD へ戻す / 持ち主がコミット / 手動で取り込み直す / 削除」のどれか。
4. D1 が承認されていれば、`backend/gateway/GatewayServer/NormalProgressClient.cs` と `backend/gateway/GatewayServer/RemoteProgressCoordinator.cs` の 2 件だけを HEAD へ戻す。戻す直前に、2 件が `90efe0d3` の内容と一致することをもう一度確かめる（`git diff --quiet 90efe0d3 -- <path>`）。一致しなければ戻さずに報告する。
5. 「不要」と判定した一時ファイル（`.trusted-player-*.tmp` 7 件、`UnityCliTemp-*.meta` 1 件）の削除コマンドを、未実行のまま `triage-v2.md` に書く。

**エージェント完了条件**

- `triage-v2.md` があり、17 件すべてに手動の判定と根拠がある。
- D1 が承認されていれば、2 件について `git diff --quiet HEAD -- <path>` が成功する。承認されていなければ、戻していない。
- 手順 4 以外で、作業ツリーのファイルを変えていない。

**利用者待ち** D1。「取りこぼしあり」のファイルの取り込み直し。一時ファイルの削除。「作業中」のファイルのコミット（持ち主が行う）。

**禁止** `git stash`、`git checkout -- .`、2 件以外のファイルを戻すこと、他者の変更をコミットすること。

---

## T15 失敗 B の再現と診断ログ

**目的** 保存なしの 8 セッションで出る `Unavailable` の原因を、ログから区別できるようにする。`Unavailable` の後にセッションが固まる挙動をテストで固定する。

**背景** 計画書 R-06 の B。`outputs/remediation-20261110/T06/root-cause.md` §2。行番号は HEAD（`287e6fd3`）の版で読む。MAIN の作業ツリーの 2 ファイルは古いので、行番号が合わない。

**作業場所** 新しい worktree `.worktrees/remediation-t15-unavailable`、ブランチ `remediation/t15-unavailable`（`develop` から）。

**手順**

1. `backend/gateway/GatewayServer.Tests` の既存の `RemoteProgressCoordinator` のテストを読み、`IRemoteProgressTransport` を差し替える作りを確かめる。
2. 赤いテストを書く。偽の transport が command に `Unavailable` を返した後、**別の** command が `Unknown` になること、同じ key と payload の再送だけが通ることを示す。これは現在の挙動を固定するテストで、最初から緑になる。挙動が設計どおりかどうかは判断しない。
3. `NormalProgressClient.cs` が `Unavailable` を返す 6 か所（HTTP の失敗、`Content-Length` の超過、本文の超過、応答の検証失敗、期限切れ、通信の例外）に、原因を区別できるログを入れる。ログの形は既存の `DBG-PROGRESS-SEND-FAILED` に合わせ、原因の種類、操作名、経過時間を出す。応答の本文、トークン、利用者の識別子は出さない。
4. `RemoteProgressCoordinator.cs` の、ログのない `Unavailable` の経路（admission の応答、admission の通信失敗、command の検証失敗、snapshot の不一致、query の失敗）にも同じ形のログを入れる。
5. 6 か所のそれぞれについて、偽の HTTP 応答でその経路を通し、ログが 1 行出ることを確かめるテストを書く。
6. 返す値、状態の遷移、タイムアウトの値を変えない。
7. ゾーン在籍の残留（R-06 の C）は、どのコードが在籍を消すかを調べ、`outputs/remediation-20261110/T15/zone-occupancy.md` に「消える契機 / 待ち時間の出どころ / 未確認の点」を書くだけにする。修正しない。
8. 独立レビューを受ける（ログに秘密が出ないこと、挙動が変わらないことを見てもらう）。

**エージェント完了条件**

- `dotnet test backend/gateway/GatewayServer.Tests` が、追加したテストを含めて失敗 0。
- `git diff develop...HEAD` に、`return`、状態の代入、タイムアウトの定数の変更がない（ログの行とテストだけ）。
- 6 か所と coordinator の 5 経路のそれぞれに、対応するテストがある。
- `zone-occupancy.md` がある。
- 独立レビューの結果があり、ブロッカーと主要の指摘が残っていない。

**利用者待ち** push。`UnknownCommandKey` で固まる挙動を変えるかどうかの判断。

**禁止** タイムアウトの引き上げ。`Unavailable` を別の値に変えること。固まる挙動の修正。

---

## T16 製品クライアントの受理確認

**目的** T06 のブランチが送るようになった「同じ revision の kind 2 batch」を、Unity のクライアントが受け入れるかを確かめる。D9 の判断材料を作る。

**背景** 計画書 R-06 の A。Gateway は、定期更新が先に届いた後の `SetCharacterClass` の成功に、同じ revision の batch を送る（`remediation/t06-s2-batch` の `GatewayServer.cs`、`ApplyRemoteCommandCompletion` の中）。bot はこれを受け入れるように緩めた（`tools/startertown-stage6/remote-load/CommandBeginRule.cs`）。独立レビューは「Unity クライアントの扱いは未確認」と指摘している。

**作業場所** MAIN と `.worktrees/remediation-t06-s2-batch`。読み取りだけ。

**手順**

1. `unity/Assets/` で、`ProgressStateBatch` の begin を受ける側のコードを探す（`_Client` と `_Shared` の `.cs` に絞る）。
2. クライアントが begin を拒否する条件を全部書き出す。特に、batch の revision とクライアントの現在の revision の比較が `>` か `>=` かを、ファイルと行で示す。
3. 修正前の bot の規則（`git show develop:tools/startertown-stage6/remote-load/BatchState.cs` と `RemoteBot.cs`）と並べ、bot がクライアントより厳しかったのか、同じだったのかを表にする。
4. クライアントが同じ revision の batch を拒否する場合は、その結果（切断、無視、例外）をコードから読み取る。
5. `outputs/remediation-20261110/T16/client-acceptance.md` に、結論を次の 3 つのどれかで書く。
   - クライアントは受け入れる。bot が厳しすぎた（bot の変更は「負荷ツールの誤りの訂正」と言える）。
   - クライアントは拒否する。Gateway の変更は製品クライアントを壊す（T06 のブランチは入れられない）。
   - コードからは決まらない。確かめるのに要る実行を書く。
6. `outputs/remediation-20261110/T06/local-prep/REVIEW-REQUEST.md` の 6 番の「bot の検査を緩める変更は含めていない」は事実と違う。訂正案を `client-acceptance.md` の末尾に書く（`REVIEW-REQUEST.md` 自体は書き換えない）。

**エージェント完了条件**

- `client-acceptance.md` があり、比較の根拠がファイルと行で示されている。
- 結論が上の 3 つのどれかである。
- リポジトリと `outputs/.../T06/` を変えていない。

**利用者待ち** D9。結論が「決まらない」の場合の Unity での実行。

**禁止** クライアントや bot のコードを直すこと。worktree で Unity を起動すること。

---

## T17 実環境での確認

**目的** 失敗 A の修正が、実際のスタックで 8 bot を通ることを確かめられる状態にする。

**背景** 利用者は NOTE の Stage5 で確かめると決め、backend 一式を同じコミットから作り直すと決めた。ローカルの準備は済んでいる。失敗を観測した環境は NOTE ではない（Gateway と Progress は Pi の k3s、Zone は i3server、bot は Azure VM）。NOTE で通っても、元の環境で直った証明にはならない。

| 済んだもの | 場所 |
|---|---|
| 配備計画（停止窓の手順、go/no-go 17 項目） | `outputs/remediation-20261110/T06/deploy-plan-opus.md` |
| backend 5 種の発行物（122 件）と一覧、zip | `outputs/remediation-20261110/T06/local-prep/backend-t06-9da38752/` ほか |
| 切替、展開、rollback のスクリプト（MAIN での dry-run まで） | `outputs/remediation-20261110/T06/local-prep/scripts/` |
| レビュー依頼 | `outputs/remediation-20261110/T06/local-prep/REVIEW-REQUEST.md`、`REVIEW.md` |
| ローカルのテスト | GatewayServer.Tests 1709、ProgressServer.Tests 436、E2ETests 83、bot 自己検査 244 |

**前提** T16 の結論が「クライアントは拒否する」なら、このタスクを始めずに「中断」とする。

**作業場所** MAIN。`outputs/remediation-20261110/T17/` に書く。NOTE には接続しない。

**手順**

1. `deploy-plan-opus.md` §4 の事前作業 P1〜P8 のうち、済んだものと残ったものを表にする。残りは P5（切替手順の独立レビュー）、P6（識別情報の取得スクリプトと bot 起動スクリプトの pin の更新）、P7（bot の作り直しと hash の一覧）の見込みである。現物で確かめる。
2. P6 と P7 を行う。bot は `.worktrees/remediation-t06-s2-batch` の `tools/startertown-stage6/remote-load` を Release でビルドし、`--self-test` と `--wire-fixture` を通し、DLL と依存の SHA256 を一覧にする。スクリプトは `outputs/remediation-20261110/T17/` に新しい名前で書き、元の版との差分を残す。
3. P5 を受ける。レビュー担当に渡すのは、`REVIEW.md`、スクリプト 3 本とその差分、発行物の一覧、`deploy-plan-opus.md` §5 と §6、T16 の訂正案である。未決の論点（rollback の方式、`web.config` を除く扱い、`ProgressDomain.deps.json` がなくなること）は、レビュー担当の意見を付けて利用者に上げる。
4. 停止窓の当日に利用者と操作担当が使う 1 枚の手順書 `outputs/remediation-20261110/T17/runbook.md` を書く。`deploy-plan-opus.md` §5 を、確定した値で埋めた形にする。合格の条件は計画のとおり（`CommandBatchTerminalMismatch` を含む失敗コード 4 種が出ない、`Failure=null`、保存間隔 5 秒で 600 秒）。冒頭に「NOTE での合格は、元の環境の証明ではない」と書く。
5. D10 が「確かめる」なら、元の環境での確認の手順を `outputs/remediation-20261110/T17/original-env.md` に書く。前提は、T13 が済み、`t06-s2-batch` が `develop` に入り、利用者が `backend-cicd` を手動で起動して k3s へデプロイすることである。bot は Azure VM から、失敗を観測したときと同じ条件（8 セッション、保存 5 秒と保存 0 の 2 回）で流す。

**エージェント完了条件**

- P1〜P8 の状態の表がある。
- bot の Release ビルドが成功し、`--self-test` と `--wire-fixture` が通り、hash の一覧がある。
- 切替手順の独立レビューの結果があり、ブロッカーが残っていない。レビューの許可が出なかった場合は、その旨を記録する。
- `runbook.md` があり、値の欠けている箇所がない（当日にしか決まらない値は、取得するコマンドを書く）。秘密の値を含まない。
- NOTE、Pi、i3server、Azure VM のどれにも書き込んでいない。

**利用者待ち** 停止窓の日時と立会者（D11）。NOTE での停止、切替、起動、bot の実行。接続キーを bot に渡す当日の許可。`t06-s2-batch` の push と統合。元の環境での確認（D10）。

**禁止** NOTE のサービスやタスクの操作。DPAPI の秘密を読むこと、移すこと。合格の条件を緩めること。停止窓の外で `Control-NotebookRuntime.ps1 -Action Status` を実行すること（書き込みを伴う）。

---

## T18 証跡試験と T03 の残り

**目的** AuditLog の証跡試験 8 件を、機械に固定されたパスなしで実行できるようにする。プロセス終了試験のフレークの原因を確かめる。

**背景** 計画書 R-14。証跡の 3 クラスは、`C:\Users\h2005\.codex\worktrees\player-audit-logging\SeamlessMMO\outputs\player-audit\stage6b` を固定の親フォルダとして要求する。`35a0a745` は、プロセスを終了させた後にロックの解放を待つ修正で、全件実行 3 回で再発していないが、原因は推定のままである。

**作業場所** `.worktrees/remediation-t03-ci-backend-tests` から新しいブランチ `remediation/t18-audit-evidence` を切る（T13 で `t03` が入った後は `develop` から）。

**手順**

1. 3 か所（`QueryCliCrashRunner.cs`、`CollectorFilesystemAccessDenialTests.cs`、`PartitionMaintenanceV7PostgresTests.cs`）の固定パスの検査が、何を守るためのものかを読む。`docs/player-audit/` の Stage6B の文書に、この親フォルダを固定する理由が書かれているかを調べる。
2. 理由が「証跡の置き場所を 1 か所に限る」だけなら、親フォルダを環境変数 `AUDIT_STAGE6B_EVIDENCE_ROOT` で渡せるようにする。未設定のときは今の固定パスを使う。フォルダ名の形（`<phase>-<32 桁の hex>`）、reparse point の拒否、nonce の検査は変えない。理由がそれ以外（例: 別の検証がこのパスを前提にする）なら、変えずに `outputs/remediation-20261110/T18/why-fixed.md` に書いて、手順 3 を飛ばす。
3. CI の証跡の 3 ステップが、runner の作業フォルダの下に親フォルダを作って実行するように変える。クラスごとに別のステップ、別の nonce という作りは保つ。
4. プロセス終了試験のフレークを調べる。`35a0a745` の待ちを外した状態で、`CollectorUpgradeProcessKillTests` を含む全件実行を 10 回流し、失敗の回数と、失敗時に子プロセスがまだ生きていたかどうかを記録する。次に待ちを入れた状態で 10 回流す。原因が「終了の通知が、プロセスの終了より先に返る」と確かめられたら、待ちをロックの解放ではなくプロセスの終了に対して行う形に直す。確かめられなければ、今の修正のままにして、分かったことを書く。

**エージェント完了条件**

- 手順 2 を行った場合: 環境変数を設定した 3 回の実行（クラスごと）で 8 件が合格する。環境変数なしの実行で、証跡に依らない試験が失敗 0。
- 手順 2 を行わなかった場合: `why-fixed.md` がある。
- フレークについて、20 回分の記録と、原因が「確定 / 未確定」のどちらかの結論がある。
- 既存の検査（フォルダ名、reparse point、nonce）を弱めていない。

**利用者待ち** push。runner（LocalSystem）で証跡のステップを有効にするかどうか。

**禁止** 証跡の試験を `Skip` にすること。失敗する試験を CI から外すこと。

---

## T19 k8s 変更の適用準備

**目的** T07 の変更を、利用者がクラスタへ安全に適用し、バックアップから戻せることを確かめられる状態にする。

**背景** 計画書 R-08、R-09。独立レビューの残りの指摘は 3 つある。適用すると PostgreSQL と Redis の Pod が作り直される。バックアップの Pod は uid 70 で動き、local-path の PVC では `fsGroup` が効かない可能性がある。Progress の `readOnlyRootFilesystem` は検証スクリプトの制約で見送った。

**作業場所** `.worktrees/remediation-t07-k8s-hardening`。読み取りと `outputs/remediation-20261110/T19/` への書き込み。

**手順**

1. `kubectl kustomize deploy/k8s/overlays/pi-gate1 --load-restrictor LoadRestrictionsNone` の結果と、`develop` の同じ render との差分を取り、Pod のテンプレートが変わるワークロードを一覧にする。
2. 適用の手順書 `outputs/remediation-20261110/T19/apply-runbook.md` を書く。内容は、事前の `pg_dump`（手動）、利用者 0 の確認、適用の順序、各ワークロードの起動の確認、戻し方（`develop` のマニフェストの再適用）。コマンドは `kubectl` の読み取りと適用を分けて書く。
3. バックアップの確認の手順を書く。`kubectl create job --from=cronjob/<名前>` で手動の Job を作り、ダンプができること、権限の失敗が出ないことを見る。失敗した場合の直し方（initContainer で所有者を変える、など）は案として書くだけにする。
4. 復元の試験の手順を書く。ダンプを別のデータベースに戻し、テーブルの数と主要なテーブルの行数を元と比べる。稼働中のデータベースには戻さない。
5. Progress の `readOnlyRootFilesystem` について、`deploy/validate-stage6-deployment.ps1` の「mount は 1 つ」の検査が何を守っているかを読み、検査を変えずに済む方法（例: Progress が書く場所をなくす）があるかを `outputs/remediation-20261110/T19/progress-readonly.md` に書く。実装しない。

**エージェント完了条件**

- 差分の一覧、`apply-runbook.md`、`progress-readonly.md` がある。
- 手順書のコマンドは、ワークロードと CronJob の実際の名前を使っている（render の結果と照合する）。
- クラスタに接続していない。

**利用者待ち** クラスタへの適用。手動のバックアップと復元の試験。

**禁止** `kubectl apply`、`kubectl create`、`kubectl delete`。検証スクリプトの検査を緩めること。

---

## 3. 初版タスクの状態（参照用）

詳しい結果は計画書 §3 にある。受入条件の原文は `outputs/remediation-20261110/docs-v1/remediation-tasks_20261110.md` にある。

| 初版 | 状態 | 残りを扱うタスク |
|---|---|---|
| T01 | 済み | T14 |
| T02 | ブランチで済み | T12（キー、worktree）、T13 |
| T03 | ブランチで済み、push 済み | T12（リモートブランチ）、T13、T18 |
| T04、T05、T08、T09、T10 | ブランチで済み | T13 |
| T06 | 一部 | T15、T16、T17 |
| T07 | ブランチで済み | T13、T19 |
| T11 | 済み | 採否の判断（D12）だけ |

## 4. 最終確認

全タスクの後に、次を確かめて報告する。

1. `git status --short` が、着手時と T14 の手順 4 の差だけで変わっていること。
2. `git ls-remote origin 'refs/heads/remediation/*'` が、利用者の承認した push と一致すること。
3. `outputs/remediation-20261110/` の T12〜T19 に、秘密の値を含むファイルがないこと（`gatewayConnectionKey`、`password`、`token`、`secret` で検索し、当たった行が値でないことを見る）。
4. T12〜T19 の状態の一覧表。「承認待ちで終了」のタスクは、利用者待ちの項目を 1 行ずつ並べる。

## 5. 変更履歴

| 版 | 日付 | 内容 |
|---|---|---|
| 1.0 | 2026-11-10 | 初版（T01〜T11） |
| 2.2 | 2026-11-12 | 冒頭に実施結果と残り（N1〜N5、U1〜U6）を追加 |
| 2.1 | 2026-11-10 | 利用者の回答を §0.5 に記録。T12 と T13 の利用者待ちを回答に合わせた |
| 2.0 | 2026-11-10 | 実行スレッドの結果を反映。終わりの定義（§0.2）、着手前の質問（§0.5）、push と Unity 実行の規則を追加。残りの作業を T12〜T19 に組み直した |
