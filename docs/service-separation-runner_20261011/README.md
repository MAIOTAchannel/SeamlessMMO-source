# 専用runner・normal構成adapter 作業記録

承認済み24計画、W0資料、固定fixture条件は変更していません。実装は専用worktree `P:/UnityProjects/SeamlessMMO-fixture-20261011`、branch `codex/service-separation-fixture-20261011` に分離しています。desktop worktree APIが接続不能のためGit CLIで作成しました。コミット・pushは未実施です。

## 実装

- [controller](P:/UnityProjects/SeamlessMMO-fixture-20261011/tools/service-separation-fixture/runner.py): 所有コンテナ、localhost endpoint、固定image、ソース・成果物hash、承認scope、失敗証跡、統計・校正budgetの検査。
- [M02 Probe](P:/UnityProjects/SeamlessMMO-fixture-20261011/tools/service-separation-fixture/M02Probe/Program.cs): real canonical Progress HTTP、16 synthetic actors、固定catalog、Buy/Sell、friend read、receipt/input hash照合。
- [測定trace](P:/UnityProjects/SeamlessMMO-fixture-20261011/tools/service-separation-fixture/M02Probe/MixedTrace.cs): seed42、warmup30秒、measurement120秒、drain30秒。quiet30秒は準備時間へ計上。
- [診断host](P:/UnityProjects/SeamlessMMO-fixture-20261011/tools/service-separation-fixture/FixtureHost/DiagnosticProgressHost.cs): 元Progressロジックと2ファイルの診断instrumentation。到着・worker受付・HTTP終端、bounded SQL状態sample。未観測のlockを待機0と推定しない。
- [normal adapter](P:/UnityProjects/SeamlessMMO-fixture-20261011/tools/service-separation-fixture/Adapter/README.md): 実Auth/Gateway/ZoneManager/ProgressとFakeZone/TestGameClient。生成copyの5つのbindだけloopback化。元製品ソースへ変更なし。

## 確認した範囲

`runs/m02-setup-01`でBuy/Sell残高、duplicate一回性、耐久receipt2件、input hash、wallet、入力変更拒否、friend read、無認証拒否、旧consumer read/write拒否を確認しました。`runs/normal-setup-02`で実Auth→Gateway接続、Zone参加、認証済みZone bindingを確認しました。実Unityクライアントの確認は未実施です。

`normal-setup-01`はparentのstdout JSON抽出失敗として証跡を保持し、その後の別ケース02で抽出を修正しています。成功ケースへの置換はしていません。

最終v4ではcontrollerの単体24件、Probeの単体31件が成功しました。ProbeのRelease build成功と保存TRXを確認しています。独立レビューはsetup/read-only preflightの範囲でapproveです。`runs/m02-setup-v4/setup/result.json`はvalidで上記9つの整合・拒否条件を再確認、`resource-preflight-v4.json`は30観測sampleを保存しinvalidです。fixture所有コンテナの削除を確認し、このv4実行開始時の既存4コンテナはすべて継続稼働、新規稼働コンテナ残留0です。

実際のinvalid理由はWSL VM、container CPU/RSS/disk残差の未帰属、取得不能process CPU、process出入りです。host CPUの参考値だけをquiet gate合格に転用していません。観測preflightはDB接続・CREATE DATABASEを行いません。

最新版の再現証跡は`source-input-v4.json`（903件）、`build-closure-v4.json`（286成果物、依存package54件、欠落0）、`consumed-snapshot-v4.zip`です。実ソース・DLL・packageのhash一致を親でも再確認しました。v2/v3と過去の失敗TRXは旧記録として保持しています。ZIPはrunごとの出力ではなく準備用snapshotです。

## M02実行gate

現在、WSL/VM/containerのCPU・RSS・disk残差、非所有DB接続、SQL連続待機区間の帰属がunknownです。Windowsホスト観測とSQL状態samplingだけでは、固定評価条件の帰属要件を満たしません。samplerはunknownでinvalidを返し、負荷開始前に止めます。校正、A/A、計測on/off、最終trace固定は未実施です。M02校正の有効runは0です。

setupの独立レビュー承認はsetup/preflightに限定します。05/06の故障条件、measurement/trace/timing、資源帰属の受入を省略して校正承認へ転用してはいけません。

## 再開条件

1. 専用worktreeの最新versioned source inventory/build closure/SDK/成果物hashと固定manifestを照合する。旧sealは後続build前の記録なので新版へ読み替えない。
2. WSL/container残差・fixture RSS/disk・非所有DB接続・SQL待機区間を実測で帰属させるobserverを実装し、unknownを解消する。SQLsample不在を0としない。
3. scoped 05/06のBusy未受付、Unavailable/commit unknown同一ID再照合、旧consumer拒否、認可境界を受入する。新コードhashへ独立レビューを結合する。
4. quiet30秒、全66runの準備39分/phase231分/全体270分以内、A/A・on/off上限を満たす場合だけ校正する。固定条件を緩和しない。出力は毎回新規path、所有tokenは環境だけに注入する。

詳細証跡は [runner outputs](P:/UnityProjects/SeamlessMMO-fixture-20261011/outputs/service-separation-runner-20261011) に保存しています。既存fixture出力の再実行・上書き、liveDBへの接続、image pull、共有DBのDROP、既存service/Editorの停止はしないでください。

開始時の5コンテナのうち1 IDは後の確認時に消えていました。原因は未確認です。fixture cleanupは新規作成・owner/image/ID検証済みコンテナだけを対象にしています。既存4コンテナは稼働を確認しました。「既存コンテナ全て継続稼働」とは報告しません。

最終test/review/hash保持確認は [検証記録](verification.json) に記載します。

再開時は校正開始前に`setup-gates-v4.json`の未承認reviewを新しい実測証跡とコードhashへ結合します。全data/config/trace/Probe/Host入力は負荷前に完全一致照合し、消費後の照合も別証跡に残します。observer改修・再build後はv4承認を流用せず、新しいversionのsealとレビューを作成してください。既存run pathの再利用や、保存済みtoken hashからtokenを再構成する試みはしないでください。
